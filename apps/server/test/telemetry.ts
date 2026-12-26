import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { Kysely, PostgresDialect, sql } from 'kysely';
import type { Pool, Client } from 'pg';
import type { FastifyInstance } from 'fastify';
import { digest } from '../src/context.ts';
import { decodeBatch, encodeBatch, mediaType } from '../src/telemetry/codec.ts';
import { syntheticBatch } from '../src/telemetry/synthetic.ts';
import { processOne } from '../src/telemetry/project.ts';
import { snapshot } from '../src/telemetry/dashboard.ts';
import { archiveInfo, persist, resolveDevice, IngestError } from '../src/telemetry/store.ts';

export async function checkPipeline(
  api: FastifyInstance,
  pool: Pool,
  admin: Client,
  cookie: string,
  token: string,
) {
  const db = new Kysely<unknown>({ dialect: new PostgresDialect({ pool }) });
  const source = (await resolveDevice(db, 'Bearer ' + token))!;
  const stream = randomUUID(),
    time = 1700000000000;
  const post = (no: number, body: Buffer, key = token) =>
    api.inject({
      method: 'POST',
      url: '/v1/streams/' + stream + '/batches/' + no,
      headers: { authorization: 'Bearer ' + key, 'content-type': mediaType },
      payload: body,
    });
  const get = (path: string) => api.inject({ url: '/v1/' + path, headers: { cookie } });
  const body = syntheticBatch(stream, 0, time);
  assert.equal((await post(0, body, '')).statusCode, 401);
  assert.equal((await post(0, Buffer.alloc(3))).statusCode, 422);
  assert.equal((await post(1, body)).statusCode, 400);
  const last = syntheticBatch(stream, 1, time + 1000, 1, true);
  assert.deepEqual((await post(1, last)).json(), { code: 'out_of_order', expected_no: '0' });
  await assert.rejects(
    persist(db, source, decodeBatch(body), body, 1n),
    (e) => e instanceof IngestError && e.status === 507,
  );
  assert.equal((await admin.query('SELECT count(*)::int n FROM relay.stream')).rows[0].n, 0);
  const responses = await Promise.all([post(0, body), post(0, body)]);
  assert.deepEqual(responses.map((r) => r.statusCode).sort(), [200, 201], responses[0].body);
  assert.equal(responses[0].json().sha256, digest(body).toString('hex'));
  assert.equal((await post(0, syntheticBatch(stream, 0, time + 10))).statusCode, 409);
  const before = (await get('dashboard')).json();
  assert.equal(before.streams.length, 1);
  assert.equal(before.points.length, 0);
  assert.equal((await get('archives/' + before.ref)).statusCode, 409);
  assert.equal((await post(1, last)).statusCode, 201);
  assert.equal((await post(0, body)).statusCode, 200);
  assert.equal((await post(2, syntheticBatch(stream, 2, time))).statusCode, 409);
  assert.ok(await processOne(db));
  assert.ok(await processOne(db));
  assert.equal(await processOne(db), false);
  const after = await get('dashboard?seconds=60&ref=' + before.ref);
  assert.equal(after.statusCode, 200, after.body);
  const { points, streams } = after.json();
  assert.equal(points.length, 2);
  assert.ok(points[0].cpu > 0 && points[0].gpu > 0 && points[0].fps > 0 && points[0].ping > 0);
  assert.equal(streams[0].projected, '2');
  assert.equal(streams[0].bytes, String(body.length + last.length));
  const raw = (await get('archives/' + before.ref)).rawPayload;
  assert.equal(raw.subarray(0, 8).toString(), 'RELAYRAW');
  assert.equal(raw.readBigUInt64BE(10), 2n);
  let i = 18;
  for (const packet of [body, last]) {
    assert.equal(raw.readUInt32BE(i), packet.length);
    assert.deepEqual(raw.subarray(i + 4, i + 36), digest(packet));
    assert.deepEqual(raw.subarray(i + 36, i + 36 + packet.length), packet);
    i += 36 + packet.length;
  }
  assert.deepEqual(raw.subarray(i), digest(raw.subarray(0, i)));
  const other = randomUUID();
  assert.equal(await archiveInfo(db, other, before.ref), undefined);
  assert.equal((await snapshot(db, other, { ref: before.ref }, null))?.data.streams.length, 0);
  assert.equal((await api.inject({ url: '/v1/dashboard' })).statusCode, 401);
  const bad = decodeBatch(body);
  bad.streamId = randomUUID();
  bad.samples[0].gameFrame = Buffer.from([255]);
  const { ref } = await persist(db, source, bad, encodeBatch(bad), 0n);
  await processOne(db);
  assert.equal((await get('dashboard?ref=' + ref)).json().streams[0].errors, '1');
  assert.equal((await admin.query('SELECT count(*)::int n FROM relay.batch')).rows[0].n, 3);
  assert.equal((await sql`SELECT 1 FROM relay.batch`.execute(db)).rows.length, 0);
  // Unknown SDK versions can still be archived byte-for-byte.
  const unknown = {
    ...decodeBatch(body),
    streamId: randomUUID(),
    schemaSha256: Buffer.alloc(32),
    finalBatch: true,
  };
  const otherBody = encodeBatch(unknown);
  const unsupported = await persist(db, source, unknown, otherBody, 0n);
  await processOne(db);
  const failure = (await get('dashboard?ref=' + unsupported.ref)).json();
  assert.equal(failure.streams[0].errors, '1');
  assert.deepEqual(failure.points, []);
  assert.deepEqual((await get('archives/' + unsupported.ref)).rawPayload.subarray(54, -32), otherBody);

  const series = {
    ...decodeBatch(body),
    streamId: randomUUID(),
    finalBatch: true,
    samples: [
      { capturedUnixMs: '12001', hardware: { cpuPercent: 0 } },
      { capturedUnixMs: '13000', hardware: { cpuPercent: 50 } },
      { capturedUnixMs: '24000', gap: { reason: 1, endUnixMs: '35000' } },
      { capturedUnixMs: '36000', hardware: { gpuPercent: 90 } },
    ],
  };
  const saved = await persist(db, source, series, encodeBatch(series), 0n);
  await processOne(db);
  const aggregated = (await get('dashboard?seconds=3600&ref=' + saved.ref)).json();
  assert.equal(aggregated.bucket, 12000);
  assert.equal(aggregated.points.length, 3);
  assert.equal(aggregated.points[0].cpu, 25);
  assert.equal(aggregated.points[1].gap, true);
  assert.equal(aggregated.points[2].cpu, null);
  assert.equal(aggregated.points[2].gpu, 90);
}
