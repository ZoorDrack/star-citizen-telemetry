import { telemetry } from './telemetry/routes.ts';
import { IngestError } from './telemetry/store.ts';
import { timingSafeEqual } from 'node:crypto';
import { betterAuth } from 'better-auth';
import { Kysely, PostgresDialect, sql } from 'kysely';
import type { FastifyInstance, FastifyRequest, FastifyReply } from 'fastify';
import type { Pool } from 'pg';
import { asOwner, digest, limit, type Database } from './context.ts';
import { devices } from './devices.ts';

type AuthConfig = { origin: string; secret: string; setupKey: string };
function identity(db: Database, config: AuthConfig, setup = false) {
  // Schema introspection needs a separate connection. The regular instance validates it.
  // Setup runs on the existing transaction and must not open another connection.
  return betterAuth({
    baseURL: config.origin,
    secret: config.secret,
    trustedOrigins: [config.origin],
    database: { db, type: 'postgres', transaction: !setup },
    advanced: { database: { generateId: 'uuid', validateSchema: !setup }, useSecureCookies: true },
    user: { modelName: 'auth_user' },
    account: { modelName: 'auth_account' },
    verification: { modelName: 'auth_verification' },
    session: { modelName: 'auth_session', expiresIn: 7 * 86400, disableSessionRefresh: true },
    emailAndPassword: { enabled: true, minPasswordLength: 12, disableSignUp: !setup, autoSignIn: false },
    telemetry: { enabled: false },
  });
}

type Credentials = { email: string; password: string };
type Setup = Credentials & { name: string; setupKey: string };
const fields = {
  email: { type: 'string', maxLength: 254 },
  password: { type: 'string', minLength: 12, maxLength: 128 },
};
const body = (properties: Record<string, object>) => ({
  body: { type: 'object', additionalProperties: false, properties, required: Object.keys(properties) },
});

function sessionHeaders(request: FastifyRequest) {
  return new Headers({ cookie: request.headers.cookie ?? '' });
}

export function registerIdentity(api: FastifyInstance, pool: Pool, config: AuthConfig) {
  if (
    config.secret.length < 32 ||
    config.setupKey.length < 32 ||
    config.setupKey === config.secret ||
    !config.origin.startsWith('https://') ||
    new URL(config.origin).origin !== config.origin
  ) {
    throw new Error('Check RELAY_ORIGIN, BETTER_AUTH_SECRET and RELAY_SETUP_KEY');
  }
  api.register(async (routes) => registerRoutes(routes, pool, config));
}

function registerRoutes(api: FastifyInstance, pool: Pool, config: AuthConfig) {
  const db = new Kysely<unknown>({ dialect: new PostgresDialect({ pool }) });
  const auth = identity(db, config);
  async function user(request: FastifyRequest) {
    const result = await auth.api.getSession({ headers: sessionHeaders(request) });
    return result?.user;
  }

  api.addHook('onRequest', async (request, reply) => {
    reply.header('Cache-Control', 'no-store');
    const origin = request.headers.origin;
    if (
      (origin && origin !== config.origin) ||
      (request.method !== 'GET' && !request.routeOptions.config.machine && origin !== config.origin)
    ) {
      return reply.code(403).send({ code: 'origin' });
    }
  });
  api.setErrorHandler((error, _request, reply) => {
    if (error instanceof IngestError)
      return reply.code(error.status).send({ code: error.message, expected_no: error.expected });
    const status = (error as { statusCode?: number }).statusCode ?? 500;
    if (status === 429) return reply.code(429).send({ code: 'rate_limited' });
    if (status >= 400 && status < 500) return reply.code(status).send({ code: 'invalid_request' });
    return reply.code(503).send({ code: 'unavailable' });
  });

  api.get('/ready', async () => {
    await sql`SELECT 1 FROM relay.projection_job LIMIT 1`.execute(db);
    return { status: 'ready' };
  });

  api.get('/v1/session', async (request) => {
    const current = await user(request);
    if (!current) {
      const { rows } = await sql`SELECT 1 FROM relay.installation LIMIT 1`.execute(db);
      return { setupRequired: !rows.length, user: null };
    }
    const result = await asOwner(db, current.id, (tx) =>
      sql<{
        role: string;
      }>`SELECT platform_role AS role FROM relay.account WHERE owner_id=${current.id}`.execute(tx),
    );
    if (!result.rows[0]) throw new Error('Missing Relay account');
    return {
      setupRequired: false,
      user: { name: current.name, email: current.email, role: result.rows[0].role },
    };
  });

  // No catch-all Better Auth handler. Only this serialized setup route can sign up.
  api.post<{ Body: Setup }>(
    '/v1/setup',
    {
      config: limit(5),
      schema: body({
        ...fields,
        name: { type: 'string', pattern: '\\S', maxLength: 64 },
        setupKey: { type: 'string', maxLength: 256 },
      }),
    },
    async (request, reply) => {
      const { name, email, password, setupKey } = request.body;
      if (!timingSafeEqual(digest(setupKey), digest(config.setupKey)))
        return reply.code(403).send({ code: 'invalid_key' });
      const created = await db.transaction().execute(async (tx) => {
        await sql`SELECT pg_advisory_xact_lock(72540, 2)`.execute(tx);
        if ((await sql`SELECT 1 FROM relay.installation`.execute(tx)).rows.length) return false;
        const { user: admin } = await identity(tx, config, true).api.signUpEmail({
          body: { name: name.trim(), email: email.trim(), password },
        });
        await sql`SELECT set_config('relay.owner_id', ${admin.id}, true)`.execute(tx);
        await sql`INSERT INTO relay.account(owner_id, auth_subject, platform_role)
                VALUES (${admin.id}, ${admin.id}, 'admin')`.execute(tx);
        await sql`INSERT INTO relay.installation(admin_id) VALUES (${admin.id})`.execute(tx);
        return true;
      });
      return created
        ? reply.code(201).send({ created })
        : reply.code(409).send({ code: 'already_configured' });
    },
  );

  // Forward HttpOnly cookies only. Better Auth response bodies can contain session tokens.
  function finish(response: Response, reply: FastifyReply) {
    reply.header('set-cookie', response.headers.getSetCookie());
    if (!response.ok) return reply.code(response.status >= 500 ? 503 : 401).send({ code: 'auth_failed' });
    return reply.code(204).send();
  }

  api.post<{ Body: Credentials }>(
    '/v1/login',
    { config: limit(10), schema: body(fields) },
    async (request, reply) => {
      const { email, password } = request.body;
      return finish(
        await auth.api.signInEmail({ body: { email: email.trim(), password }, asResponse: true }),
        reply,
      );
    },
  );
  api.post('/v1/logout', async (request, reply) =>
    finish(await auth.api.signOut({ headers: sessionHeaders(request), asResponse: true }), reply),
  );
  devices(api, db, user);
  telemetry(api, db, user, config.origin);
}
