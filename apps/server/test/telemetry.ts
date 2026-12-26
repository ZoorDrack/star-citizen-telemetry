import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { Kysely, PostgresDialect, sql } from 'kysely';
import type { Pool, Client } from 'pg';
import type { FastifyInstance } from 'fastify';
import { digest } from '../src/context.ts';
import { decodeBatch, encodeBatch, mediaType, frameType } from '../src/telemetry/codec.ts';
import { syntheticBatch } from '../src/telemetry/synthetic.ts';
import { history } from '../src/telemetry/sessions.ts';
import { processOne, requestRebuild, rebuildOne } from '../src/telemetry/project.ts';
import { snapshot } from '../src/telemetry/dashboard.ts';
import { archiveInfo, persist, resolveDevice, IngestError } from '../src/telemetry/store.ts';

export async function checkPipeline(
  api: FastifyInstance,
  pool: Pool,
  admin: Client,
  cookie: string,
  token: string,
  migrate: () => void,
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
  assert.equal(streams[0].source, 'demo');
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

  const rebuild = (ref: string, origin = 'https://relay.example.com') =>
    api.inject({
      url: '/v1/streams/' + ref + '/rebuild',
      method: 'POST',
      headers: { cookie, origin },
    });
  const dashboard = async (ref: string, suffix = '') => (await get('dashboard?ref=' + ref + suffix)).json();
  assert.equal((await api.inject({ url: '/v1/sessions' })).statusCode, 401);
  assert.equal((await get('sessions?page=-1')).statusCode, 400);
  const sessions = (await get('sessions?page=0')).json();
  assert.equal(sessions.sessions.length, 1);
  assert.equal(sessions.sessions[0].playedMs, '1950');
  assert.equal(sessions.sessions[0].endReason, 'final');
  assert.deepEqual((await history(db, other, 0)).sessions, []);
  assert.equal(await requestRebuild(db, other, before.ref), 'missing');
  assert.equal((await rebuild(before.ref, 'https://elsewhere.example')).statusCode, 403);
  assert.equal((await rebuild(randomUUID())).statusCode, 404);
  for (const q of [
    '&to=10',
    '&from=10',
    '&from=9&to=1',
    '&from=0&to=1&seconds=60',
    '&from=foo&to=100',
    '&session=0',
  ]) {
    assert.equal((await get('dashboard?ref=' + before.ref + q)).statusCode, 400);
  }
  const slice = await dashboard(before.ref, '&from=' + time + '&to=' + (time + 1000) + '&session=1');
  assert.equal(slice.points.length, 20);
  assert.equal(slice.points.at(-1).time, time + 950);
  assert.ok(slice.points[0].gpu_frame > 0);
  assert.equal(
    (await dashboard(before.ref, '&from=' + time + '&to=' + (time + 1000) + '&session=2')).points.length,
    0,
  );
  assert.equal((await dashboard(before.ref, '&from=0&to=86400000')).points.length, 0);
  const wide = await dashboard(before.ref, '&from=0&to=2000000000000');
  assert.ok(wide.points.length > 0 && wide.bucket * 480 >= wide.to);
  // Simulate an older decoder and verify there is no partial publication.
  await admin.query('UPDATE relay.performance SET gpu_ms=NULL WHERE stream_id=$1', [stream]);
  await admin.query('UPDATE relay.stream SET decoder_version=1 WHERE ref=$1', [before.ref]);
  migrate();
  assert.equal((await dashboard(before.ref)).streams[0].rebuildState, 'queued');
  assert.equal((await rebuild(before.ref)).statusCode, 409);
  assert.ok(await rebuildOne(db));
  migrate();
  const mid = await dashboard(before.ref);
  assert.equal(mid.streams[0].rebuildPosition, '1');
  assert.equal(mid.streams[0].generation, 1);
  assert.equal(mid.points[0].gpu_frame, null);
  assert.equal((await get('sessions')).json().sessions.length, 1);
  assert.ok(await rebuildOne(db));
  const published = await dashboard(before.ref);
  assert.equal(published.streams[0].generation, 2);
  assert.equal(published.streams[0].rebuildState, 'done');
  assert.deepEqual(published.points, points);
  assert.deepEqual((await get('archives/' + before.ref)).rawPayload, raw);
  assert.equal((await get('sessions')).json().sessions.length, 1);
  assert.equal((await rebuild(unsupported.ref)).statusCode, 202);
  await rebuildOne(db);
  const failed = await dashboard(unsupported.ref);
  assert.equal(failed.streams[0].rebuildState, 'failed');
  assert.equal(failed.streams[0].generation, 1);
  migrate();
  assert.equal(await rebuildOne(db), false);

  // Two sessions in a single stream. Rebuild must catch up with newly arriving batches.
  const multiId = randomUUID();
  const sample = (at: number, sequence: number, state: number) => ({
    capturedUnixMs: String(at),
    gameFrame: frameType
      .encode(
        frameType.fromObject({
          header: { sequence: String(sequence) },
          game: { state, debug: { fps: sequence } },
        }),
      )
      .finish(),
  });
  const send = async (no: number, samples: ReturnType<typeof sample>[], finalBatch = false) => {
    const batch = { ...decodeBatch(body), streamId: multiId, batchNo: String(no), samples, finalBatch };
    return persist(db, source, batch, encodeBatch(batch), 0n);
  };
  const multi = await send(0, [sample(100, 1, 3), sample(120, 2, 3), sample(130, 3, 1), sample(140, 4, 3)]);
  await send(1, [sample(190, 5, 3)]);
  await Promise.all([processOne(db), processOne(db)]);
  while (await processOne(db)) {}
  await rebuild(multi.ref);
  await rebuildOne(db);
  await send(2, [sample(260, 6, 3)], true);
  await rebuildOne(db);
  assert.equal(await rebuildOne(db), false);
  await processOne(db);
  assert.ok(await rebuildOne(db));
  const recent = (await get('sessions')).json().sessions;
  assert.equal(recent.length, 3);
  assert.equal(recent[1].playedMs, '120');
  assert.equal(recent[2].playedMs, '20');
  assert.equal(recent[2].endReason, 'menu');
  const second = await dashboard(multi.ref, '&from=100&to=261&session=2');
  assert.equal(second.points[0].fps, 4);
  assert.equal(second.points.at(-1).fps, 6);
  assert.equal(second.streams[0].rebuildState, 'done');
  assert.equal((await sql`SELECT 1 FROM relay.game_session`.execute(db)).rows.length, 0);
  // A desktop stream carries original, noncanonical messages, including
  // duplicate sequences and fields unknown to our SDK. Keep both in RAW.
  const frame = Buffer.concat([Buffer.from([0xf8, 0x07, 0x81, 0]), sample(500, 7, 3).gameFrame]);
  const game = {
    ...decodeBatch(body),
    streamId: randomUUID(),
    desktopVersion: 'relay-windows/1.0',
    gameBuild: undefined,
    finalBatch: true,
    samples: [500, 550].map((at) => ({ capturedUnixMs: String(at), gameFrame: frame })),
  };
  const compressed = encodeBatch(game);
  const captured = await persist(db, source, decodeBatch(compressed), compressed, 0n);
  assert.ok(await processOne(db));
  const live = await dashboard(captured.ref);
  assert.equal(live.streams[0].source, 'game');
  assert.equal(live.streams[0].samples, '2');
  assert.equal(live.points[0].fps, 7);
  const recorded = (await get('sessions'))
    .json()
    .sessions.find((s: { ref: string }) => s.ref === captured.ref);
  assert.equal(recorded.source, 'game');
  const bytes = (await get('archives/' + captured.ref)).rawPayload.subarray(54, -32);
  assert.deepEqual(bytes, compressed);
  assert.deepEqual(decodeBatch(bytes).samples, game.samples);
  assert.equal(await archiveInfo(db, other, captured.ref), undefined);

  // The hardware clock is independent of frame arrival. Combine the two in
  // a session, keeping missing fields distinct from legitimate zero loads.
  const mixed = {
    ...game,
    streamId: randomUUID(),
    samples: [
      sample(10000, 50, 3),
      {
        capturedUnixMs: '10030',
        hardware: { cpuPercent: 0, cpuCelsius: 65.5, gpuPercent: 98, gpuCelsius: 72 },
      },
      sample(10048, 52, 3),
      sample(11000, 53, 3),
      { capturedUnixMs: '11034', hardware: { gpuPercent: 40 } },
      sample(11090, 54, 3),
    ],
  };
  const upload = encodeBatch(mixed);
  const personal = await persist(db, source, decodeBatch(upload), upload, 0n);
  assert.ok(await processOne(db));
  const overview = await dashboard(personal.ref);
  assert.equal(overview.points.length, 2);
  assert.deepEqual(
    overview.points.map((p: Record<string, number | null>) => [
      p.time,
      p.fps,
      p.cpu,
      p.cpu_temp,
      p.gpu,
      p.gpu_temp,
    ]),
    [
      [10000, 51, 0, 65.5, 98, 72],
      [11000, 53.5, null, null, 40, null],
    ],
  );
  const filter = '&from=10000&to=11091&session=1';
  const detail = await dashboard(personal.ref, filter);
  assert.equal(detail.bucket, 50);
  assert.deepEqual(detail.points, (await dashboard(personal.ref, '&from=10000&to=11091')).points);
  assert.equal(detail.points[0].cpu, 0);
  assert.equal(detail.points[0].fps, 51);
  assert.equal(detail.points[1].gpu, 40);
  assert.equal(detail.points[2].gpu, null);
  const getSession = async () =>
    (await get('sessions')).json().sessions.find((s: { ref: string }) => s.ref === personal.ref);
  assert.equal((await getSession()).playedMs, '1090');
  assert.equal((await rebuild(personal.ref)).statusCode, 202);
  assert.ok(await rebuildOne(db));
  assert.deepEqual((await dashboard(personal.ref, filter)).points, detail.points);
  assert.equal((await getSession()).playedMs, '1090');
  assert.deepEqual((await get('archives/' + personal.ref)).rawPayload.subarray(54, -32), upload);
  assert.equal(await archiveInfo(db, other, personal.ref), undefined);
}
