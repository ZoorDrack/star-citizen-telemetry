import { Readable } from 'node:stream';
import type { FastifyInstance, FastifyRequest } from 'fastify';
import { limit, type Database } from '../context.ts';
import { decodeBatch, maxBody, mediaType } from './codec.ts';
import { IngestError, resolveDevice, persist, archive, archiveInfo, type Source } from './store.ts';
import { Simulator } from './synthetic.ts';
import { history } from './sessions.ts';
import { requestRebuild } from './project.ts';
import { snapshot, validWindow, type WindowQuery } from './dashboard.ts';

type Identify = (req: FastifyRequest) => Promise<{ id: string } | undefined>;
const uuid = {
  type: 'string',
  pattern: '^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$',
};
const querystring = {
  type: 'object',
  additionalProperties: false,
  properties: {
    ref: uuid,
    session: { type: 'string', pattern: '^[1-9][0-9]{0,18}$' },
    from: { type: 'string', pattern: '^[0-9]{1,15}$' },
    to: { type: 'string', pattern: '^[0-9]{1,15}$' },
    seconds: { type: 'string', enum: ['60', '300', '900', '3600'] },
  },
};

export function telemetry(api: FastifyInstance, db: Database, identify: Identify, origin: string) {
  const quota = BigInt(process.env.RELAY_RAW_LIMIT_BYTES ?? '0');
  if (quota < 0n || quota > 9223372036854775807n) throw new Error('Invalid RELAY_RAW_LIMIT_BYTES');
  const simulator = new Simulator(db, quota);
  api.addHook('onClose', async () => {
    await Promise.allSettled([...simulator.runs.keys()].map((owner) => simulator.stop(owner)));
  });

  const keys = new WeakMap<FastifyRequest, Source>();
  api.addContentTypeParser(mediaType, { parseAs: 'buffer', bodyLimit: maxBody }, (_req, bytes, done) =>
    done(null, bytes),
  );
  api.post<{ Params: { stream: string; no: string }; Body: Buffer }>(
    '/v1/streams/:stream/batches/:no',
    {
      bodyLimit: maxBody,
      config: { ...limit(600), machine: true },
      schema: {
        params: {
          type: 'object',
          properties: { stream: uuid, no: { type: 'string', pattern: '^(0|[1-9][0-9]{0,18})$' } },
        },
      },
      onRequest: async (req, reply) => {
        const key = await resolveDevice(db, req.headers.authorization);
        if (!key) return reply.code(401).send({ code: 'unauthorized' });
        if (req.headers['content-type'] !== mediaType || req.headers['content-encoding'])
          return reply.code(415).send({ code: 'unsupported_media' });
        keys.set(req, key);
      },
    },
    async (req, reply) => {
      let batch;
      try {
        batch = decodeBatch(req.body);
      } catch {
        return reply.code(422).send({ code: 'invalid_batch' });
      }
      if (batch.streamId !== req.params.stream || batch.batchNo !== req.params.no)
        return reply.code(400).send({ code: 'route_mismatch' });
      const result = await persist(db, keys.get(req)!, batch, req.body, quota);
      return reply.code(result.created ? 201 : 200).send(result.ack);
    },
  );

  for (const action of ['start', 'stop'] as const) {
    api.post('/v1/simulator/' + action, { config: limit(12) }, async (req, reply) => {
      const user = await identify(req);
      if (!user) return reply.code(401).send();
      const ref = await simulator[action](user.id);
      if (!ref) throw new IngestError(409, 'simulator_state');
      return { ref };
    });
  }

  api.get<{ Querystring: { page?: string } }>(
    '/v1/sessions',
    {
      schema: {
        querystring: { type: 'object', properties: { page: { type: 'string', pattern: '^[0-9]{1,7}$' } } },
      },
      config: limit(90),
    },
    async (req, reply) => {
      const user = await identify(req);
      if (!user) return reply.code(401).send();
      return history(db, user.id, Number(req.query.page ?? 0));
    },
  );
  api.post<{ Params: { ref: string } }>(
    '/v1/streams/:ref/rebuild',
    {
      schema: { params: { type: 'object', properties: { ref: uuid } } },
      config: limit(12),
    },
    async (req, reply) => {
      const user = await identify(req);
      if (!user) return reply.code(401).send();
      const state = await requestRebuild(db, user.id, req.params.ref);
      if (state === 'missing') return reply.code(404).send({ code: 'not_found' });
      if (state === 'busy') return reply.code(409).send({ code: 'already_queued' });
      return reply.code(202).send({ state });
    },
  );

  function read(owner: string, query: WindowQuery, previous?: string) {
    return snapshot(db, owner, query, simulator.runs.get(owner)?.ref ?? null, previous);
  }
  api.get<{ Querystring: WindowQuery }>(
    '/v1/dashboard',
    { schema: { querystring }, config: limit(180) },
    async (req, reply) => {
      const user = await identify(req);
      if (!user) return reply.code(401).send();
      if (!validWindow(req.query)) return reply.code(400).send({ code: 'invalid_window' });
      return (await read(user.id, req.query))!.data;
    },
  );
  api.get<{ Querystring: WindowQuery }>(
    '/v1/dashboard/live',
    {
      websocket: true,
      preHandler: async (req, reply) => {
        if (!validWindow(req.query)) return reply.code(400).send({ code: 'invalid_window' });
      },
      schema: { querystring },
      config: limit(60),
      preValidation: async (req, reply) => {
        if (req.headers.origin !== origin) return reply.code(403).send();
        if (!(await identify(req))) return reply.code(401).send();
      },
    },
    (socket, req) => {
      let previous: string | undefined;
      let timer: NodeJS.Timeout | undefined;
      socket.on('close', () => clearTimeout(timer));
      socket.on('message', () => socket.close(1008, 'Read only'));
      async function publish() {
        if (socket.readyState !== 1) return;
        try {
          const user = await identify(req);
          if (!user) return socket.close(4401, 'Expired');
          if (socket.bufferedAmount > 1024 * 1024) return socket.close(1013);
          const result = await read(user.id, req.query, previous);
          if (socket.readyState !== 1) return;
          if (result) {
            socket.send(JSON.stringify(result.data));
            previous = result.revision;
          } else socket.ping();
          timer = setTimeout(publish, 1000);
        } catch {
          socket.close(1011);
        }
      }
      void publish();
    },
  );

  api.get<{ Params: { ref: string } }>(
    '/v1/archives/:ref',
    {
      config: limit(12),
      schema: { params: { type: 'object', properties: { ref: uuid } } },
    },
    async (req, reply) => {
      const user = await identify(req);
      if (!user) return reply.code(401).send();
      const stream = await archiveInfo(db, user.id, req.params.ref);
      if (!stream) return reply.code(404).send();
      if (!stream.closed) return reply.code(409).send({ code: 'incomplete' });
      return reply
        .type('application/octet-stream')
        .header('Content-Disposition', 'attachment; filename="' + stream.stream_id + '.relayraw"')
        .send(Readable.from(archive(db, user.id, stream), { objectMode: false }));
    },
  );
}
