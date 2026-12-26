import { randomBytes, randomInt, randomUUID } from 'node:crypto';
import { sql } from 'kysely';
import type { FastifyInstance, FastifyRequest } from 'fastify';
import { asOwner, digest, limit, type Database } from './context.ts';

declare module 'fastify' {
  interface FastifyContextConfig {
    machine?: boolean;
  }
}

const alphabet = 'ABCDEFGHJKLMNPQRSTUVWXYZ23456789';
const uuid = { type: 'string', pattern: '^[a-f0-9]{8}(-[a-f0-9]{4}){3}-[a-f0-9]{12}$' };
const name = { type: 'string', maxLength: 64, pattern: '^(?=.*\\S)[^\\x00-\\x1f\\x7f]+$' };
const code = { type: 'string', pattern: '^[' + alphabet + ']{5}-[' + alphabet + ']{5}$' };
const object = (properties: Record<string, object>) => ({
  type: 'object',
  properties,
  required: Object.keys(properties),
  additionalProperties: false,
});
const idParams = object({ id: uuid });
type Pair = { pairing_id: string; name: string; owner_id: string | null; device_id: string | null };
type Identify = (request: FastifyRequest) => Promise<{ id: string } | undefined>;
const machine = (max: number) => ({ ...limit(max), machine: true });

export function devices(api: FastifyInstance, db: Database, identify: Identify) {
  api.post<{ Body: { name: string } }>(
    '/v1/pairings',
    {
      config: machine(6),
      schema: { body: object({ name }) },
    },
    async (request, reply) => {
      const chars = Array.from({ length: 10 }, () => alphabet[randomInt(alphabet.length)]).join('');
      const userCode = chars.slice(0, 5) + '-' + chars.slice(5);
      const pollToken = 'rlp_' + randomBytes(32).toString('hex');
      await sql`DELETE FROM relay.pairing WHERE expires_at <= now()`.execute(db);
      await sql`INSERT INTO relay.pairing(code_hash,poll_hash,name)
              VALUES (${digest(userCode)},${digest(pollToken)},${request.body.name.trim()})`.execute(db);
      return reply.code(201).send({ code: userCode, pollToken, expiresIn: 300, interval: 5 });
    },
  );

  api.post<{ Body: { code: string } }>(
    '/v1/pairings/preview',
    {
      config: limit(10),
      schema: { body: object({ code }) },
    },
    async (request, reply) => {
      if (!(await identify(request))) return reply.code(401).send();
      const { rows } = await sql<Pair>`SELECT pairing_id, name FROM relay.pairing
      WHERE code_hash=${digest(request.body.code)} AND expires_at > now() AND owner_id IS NULL`.execute(db);
      return rows[0]
        ? { id: rows[0].pairing_id, name: rows[0].name, scope: 'telemetry:write' }
        : reply.code(404).send();
    },
  );

  api.post<{ Body: { id: string; code: string } }>(
    '/v1/pairings/approve',
    {
      config: limit(10),
      schema: { body: object({ id: uuid, code }) },
    },
    async (request, reply) => {
      const owner = await identify(request);
      if (!owner) return reply.code(401).send();
      const id = await asOwner(db, owner.id, async (tx) => {
        const { rows } = await sql<Pair>`SELECT pairing_id, name FROM relay.pairing
        WHERE pairing_id=${request.body.id} AND code_hash=${digest(request.body.code)}
        AND expires_at > now() AND owner_id IS NULL FOR UPDATE`.execute(tx);
        if (!rows[0]) return;
        const deviceId = randomUUID();
        await sql`INSERT INTO relay.device(owner_id, device_id, token_hash, name, pair_until)
        SELECT ${owner.id}, ${deviceId}, ${randomBytes(32)}, name, expires_at
        FROM relay.pairing WHERE pairing_id=${rows[0].pairing_id}`.execute(tx);
        await sql`UPDATE relay.pairing SET owner_id=${owner.id}, device_id=${deviceId}
        WHERE pairing_id=${rows[0].pairing_id}`.execute(tx);
        return deviceId;
      });
      return id ? reply.code(201).send({ id }) : reply.code(404).send();
    },
  );

  api.post('/v1/pairings/poll', { config: machine(60) }, async (request, reply) => {
    const token = /^Bearer (rlp_[a-f0-9]{64})$/.exec(request.headers.authorization ?? '')?.[1];
    if (!token) return reply.code(401).send();
    const result = await db.transaction().execute(async (tx) => {
      const { rows } = await sql<Pair>`SELECT pairing_id, owner_id, device_id FROM relay.pairing
        WHERE poll_hash=${digest(token)} AND expires_at > now() FOR UPDATE`.execute(tx);
      const pair = rows[0];
      if (!pair) return;
      if (!pair.owner_id) return 'pending';
      await sql`SELECT set_config('relay.owner_id', ${pair.owner_id}, true)`.execute(tx);
      const key = 'rld_' + randomBytes(32).toString('hex');
      const updated = await sql`UPDATE relay.device SET token_hash=${digest(key)}, paired_at=now()
        WHERE owner_id=${pair.owner_id} AND device_id=${pair.device_id} AND revoked_at IS NULL
        AND paired_at IS NULL AND pair_until > now() RETURNING device_id`.execute(tx);
      await sql`DELETE FROM relay.pairing WHERE pairing_id=${pair.pairing_id}`.execute(tx);
      if (updated.rows.length) return { id: pair.device_id, token: key, scope: 'telemetry:write' };
    });
    if (!result) return reply.code(410).send();
    if (result === 'pending') return reply.code(202).send({ status: result });
    return reply.send(result);
  });

  api.post('/v1/device/verify', { config: machine(30) }, async (request, reply) => {
    const token = /^Bearer (rld_[a-f0-9]{64})$/.exec(request.headers.authorization ?? '')?.[1];
    if (!token) return reply.code(401).send();
    const valid = await db.transaction().execute(async (tx) => {
      const hash = digest(token);
      await sql`SELECT set_config('relay.device_hash', ${hash.toString('hex')}, true)`.execute(tx);
      const { rows } = await sql`SELECT 1 FROM relay.device WHERE token_hash=${hash}
        AND revoked_at IS NULL AND paired_at IS NOT NULL`.execute(tx);
      return rows.length > 0;
    });
    return reply.code(valid ? 204 : 401).send();
  });

  api.get('/v1/devices', async (request, reply) => {
    const owner = await identify(request);
    if (!owner) return reply.code(401).send();
    const result = await asOwner(db, owner.id, (tx) =>
      sql`
      SELECT device_id AS id, name, created_at AS "createdAt", paired_at AS "pairedAt", revoked_at AS "revokedAt",
        CASE WHEN revoked_at IS NOT NULL THEN 'revoked' WHEN paired_at IS NOT NULL THEN 'active'
          WHEN pair_until > now() THEN 'pending' ELSE 'expired' END AS status
      FROM relay.device WHERE owner_id=${owner.id} AND NOT simulator ORDER BY created_at DESC`.execute(tx),
    );
    return { devices: result.rows };
  });

  api.patch<{ Params: { id: string }; Body: { name: string } }>(
    '/v1/devices/:id',
    {
      schema: { params: idParams, body: object({ name }) },
    },
    async (request, reply) => {
      const owner = await identify(request);
      if (!owner) return reply.code(401).send();
      const result = await asOwner(db, owner.id, (tx) =>
        sql`
      UPDATE relay.device SET name=${request.body.name.trim()} WHERE NOT simulator AND device_id=${request.params.id}
      AND owner_id=${owner.id} AND revoked_at IS NULL RETURNING device_id`.execute(tx),
      );
      return reply.code(result.rows.length ? 204 : 404).send();
    },
  );

  api.delete<{ Params: { id: string } }>(
    '/v1/devices/:id',
    { schema: { params: idParams } },
    async (request, reply) => {
      const owner = await identify(request);
      if (!owner) return reply.code(401).send();
      const result = await asOwner(db, owner.id, (tx) =>
        sql`
      UPDATE relay.device SET revoked_at=coalesce(revoked_at,now()) WHERE NOT simulator AND device_id=${request.params.id}
      AND owner_id=${owner.id} RETURNING device_id`.execute(tx),
      );
      return reply.code(result.rows.length ? 204 : 404).send();
    },
  );
}
