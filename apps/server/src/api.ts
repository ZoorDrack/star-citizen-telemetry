import websocket from '@fastify/websocket';
import rateLimit from '@fastify/rate-limit';
import { createHash } from 'node:crypto';
import Fastify from 'fastify';
import type { Pool, Client } from 'pg';

type Environment = Record<string, string | undefined>;
type Route = { org: string; operation: string };
type Summary = { participants: number; samples: number; average_fps: number };
type Report = (hash: Buffer, org: string, operation: string) => Promise<Summary | undefined>;

export function reportReader(db: Pool | Client): Report {
  return async (hash, org, operation) => {
    const result = await db.query<Summary>('SELECT * FROM relay.demo_report($1::bytea, $2::uuid, $3::uuid)', [
      hash,
      org,
      operation,
    ]);
    return result.rows[0];
  };
}

export function buildApi(env: Environment, readReport: Report) {
  const api = Fastify({
    exposeHeadRoutes: false,
    bodyLimit: 16384,
    trustProxy: env.RELAY_PROXY === '1' ? (_address, hop) => hop === 0 : false,
    ajv: { customOptions: { coerceTypes: false } },
  });
  api.register(rateLimit, { global: false });
  api.register(websocket, { options: { maxPayload: 1024 } });
  api.get('/health', async () => ({ status: 'ok' }));

  // Deployment caps are independent of database switches. Unknown values deny.
  if (
    env.FEATURE_ORGANIZATIONS !== 'true' ||
    env.FEATURE_DATA_SHARING !== 'true' ||
    env.FEATURE_GROUP_ANALYTICS !== 'true'
  )
    return api;

  const uuid = { type: 'string', pattern: '^[a-fA-F0-9]{8}(-[a-fA-F0-9]{4}){3}-[a-fA-F0-9]{12}$' };
  api.get<{ Params: Route }>(
    '/v1/demo/organizations/:org/operations/:operation/summary',
    {
      schema: {
        params: {
          type: 'object',
          required: ['org', 'operation'],
          properties: { org: uuid, operation: uuid },
        },
      },
    },
    async (request, reply) => {
      reply.header('Cache-Control', 'no-store');
      const match = /^Bearer ([0-9a-f]{64})$/.exec(request.headers.authorization ?? '');
      if (!match) return reply.code(401).send({ code: 'unauthorized' });

      const hash = createHash('sha256').update(match[1], 'ascii').digest();
      const { org, operation } = request.params;
      try {
        const summary = await readReport(hash, org, operation);
        if (!summary) return reply.code(404).send({ code: 'not_found' });
        return { source: 'synthetic', ...summary };
      } catch {
        return reply.code(503).send({ code: 'unavailable' });
      }
    },
  );
  return api;
}
