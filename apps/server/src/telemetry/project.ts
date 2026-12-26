import { sql } from 'kysely';
import { asOwner, digest, type Database } from '../context.ts';
import { decoderVersion, recordSessions, type StreamKey } from './sessions.ts';
import { decodeBatch, frameType, schemaHash, timestamp, type Sample } from './codec.ts';

type Frame = {
  header?: { sequence?: string; gameTimeUnixMs?: string };
  game?: {
    state: number;
    debug?: {
      fps?: number;
      gpuMs?: number;
      frameTimeMs?: number;
      server?: { fps?: number };
      network?: { pingMs?: number; packetLossPercent?: number };
    };
  };
};
function date(ms?: string) {
  if (!ms || Number(ms) <= 0) return null;
  if (!timestamp(ms)) throw new Error('Unsupported timestamp');
  return new Date(Number(ms)).toISOString();
}
function point(sample: Sample, index: number) {
  const base = { sample_index: index, captured_at: date(sample.capturedUnixMs)! };
  if (sample.hardware) {
    const h = sample.hardware;
    return {
      ...base,
      cpu_percent: h.cpuPercent,
      gpu_percent: h.gpuPercent,
      cpu_celsius: h.cpuCelsius,
      gpu_celsius: h.gpuCelsius,
    };
  }
  if (sample.gap) return { ...base, gap_until: date(sample.gap.endUnixMs)! };
  const frame = frameType.toObject(frameType.decode(sample.gameFrame!), {
    longs: String,
    defaults: true,
  }) as Frame;
  if (!frame.header || !frame.game) throw new Error('Incomplete game frame');
  const debug = frame.game.debug;
  return {
    ...base,
    game_state: frame.game.state,
    gpu_ms: debug?.gpuMs,
    game_at: date(frame.header.gameTimeUnixMs),
    frame_sequence: frame.header.sequence ?? '0',
    fps: debug?.fps,
    server_fps: debug?.server?.fps,
    frame_ms: debug?.frameTimeMs,
    ping_ms: debug?.network?.pingMs,
    loss_percent: debug?.network?.packetLossPercent,
  };
}

type Job = StreamKey & { job_id: string; batch_no: string };
type Stream = {
  generation: number;
  next_no: string;
  rebuild_position: string;
  rebuild_version: number | null;
  rebuild_state: string;
  decoder_version: number;
  processed: string;
};
function match(key: StreamKey) {
  return sql`owner_id=${key.owner_id} AND device_id=${key.device_id} AND stream_id=${key.stream_id}`;
}

async function lockStream(tx: Database, key: StreamKey) {
  await sql`SELECT set_config('relay.owner_id',${key.owner_id},true)`.execute(tx);
  const stream = (
    await sql<Stream>`SELECT generation,decoder_version,next_no,
      rebuild_position,rebuild_version,rebuild_state,projected+errors AS processed
    FROM relay.stream WHERE ${match(key)} FOR UPDATE`.execute(tx)
  ).rows[0];
  if (!stream) throw new Error('Stream is missing');
  return stream;
}

// Both paths verify the original bytes and run exactly the same decoder.
async function project(tx: Database, key: StreamKey, batchNo: string, generation: number, replay: boolean) {
  const { owner_id, device_id, stream_id } = key;
  const raw = (
    await sql<{ body: Buffer; body_sha256: Buffer; final_batch: boolean; status: string }>`
    SELECT body,body_sha256,final_batch,status FROM relay.batch
    WHERE ${match(key)} AND batch_no=${batchNo}`.execute(tx)
  ).rows[0];
  if (!raw || (!replay && raw.status !== 'pending')) throw new Error('Missing batch');
  let points;
  try {
    if (!digest(raw.body).equals(raw.body_sha256)) throw new Error('Checksum mismatch');
    const batch = decodeBatch(raw.body);
    if (batch.streamId !== stream_id || batch.batchNo !== batchNo || !schemaHash.equals(batch.schemaSha256))
      throw new Error('Unsupported batch');
    points = batch.samples.map(point);
  } catch {
    // Invalid input is permanent for this decoder. SQL failures must roll back the job.
    points = null;
  }
  if (!points && replay) return false;
  await recordSessions(tx, key, generation, points, raw.final_batch);
  if (points?.length) {
    await sql`INSERT INTO relay.performance(owner_id,device_id,stream_id,batch_no,generation,
      sample_index,captured_at,game_at,frame_sequence,fps,server_fps,frame_ms,ping_ms,loss_percent,
      cpu_percent,gpu_percent,cpu_celsius,gpu_celsius,gap_until,game_state,session_no,gpu_ms)
      SELECT ${owner_id},${device_id},${stream_id},${batchNo},${generation},p.*
      FROM jsonb_to_recordset(${JSON.stringify(points)}::jsonb) AS p(
        sample_index int,captured_at timestamptz,game_at timestamptz,frame_sequence numeric,
        fps real,server_fps real,frame_ms real,ping_ms real,loss_percent real,
        cpu_percent real,gpu_percent real,cpu_celsius real,gpu_celsius real,gap_until timestamptz,
        game_state int,session_no bigint,gpu_ms real)`.execute(tx);
  }
  return points !== null;
}

export async function processOne(db: Database) {
  return db.transaction().execute(async (tx) => {
    // Do not skip a locked predecessor of the same stream. Sessions span batches.
    const job = (
      await sql<Job>`SELECT j.* FROM relay.projection_job j
      WHERE NOT EXISTS (SELECT 1 FROM relay.projection_job p
        WHERE (p.owner_id,p.device_id,p.stream_id)=(j.owner_id,j.device_id,j.stream_id)
          AND p.batch_no<j.batch_no)
      ORDER BY job_id LIMIT 1 FOR UPDATE OF j SKIP LOCKED`.execute(tx)
    ).rows[0];
    if (!job) return false;
    const stream = await lockStream(tx, job);
    const ok = await project(tx, job, job.batch_no, stream.generation, false);
    await sql`UPDATE relay.batch SET status=${ok ? 'done' : 'error'}
      WHERE ${match(job)} AND batch_no=${job.batch_no}`.execute(tx);
    await sql`UPDATE relay.stream SET projected=projected+${ok ? 1 : 0},errors=errors+${ok ? 0 : 1}
      WHERE ${match(job)}`.execute(tx);
    await sql`DELETE FROM relay.projection_job WHERE job_id=${job.job_id}`.execute(tx);
    return true;
  });
}

export async function requestRebuild(db: Database, owner: string, ref: string) {
  return asOwner(db, owner, async (tx) => {
    const stream = (
      await sql<StreamKey & { rebuild_state: string }>`
      SELECT owner_id,device_id,stream_id,rebuild_state FROM relay.stream WHERE ref=${ref} FOR UPDATE`.execute(
        tx,
      )
    ).rows[0];
    if (!stream) return 'missing';
    if (['queued', 'running'].includes(stream.rebuild_state)) return 'busy';
    await sql`UPDATE relay.stream SET rebuild_state='queued',rebuild_position=0,rebuild_version=${decoderVersion}
      WHERE ref=${ref}`.execute(tx);
    await sql`INSERT INTO relay.rebuild_queue(owner_id,device_id,stream_id)
      VALUES (${owner},${stream.device_id},${stream.stream_id})`.execute(tx);
    return 'queued';
  });
}

// One checkpoint per transaction. A pending live batch is always projected before replay
// reaches it. Holding the same stream lock as ingest makes publication atomic even live.
export async function rebuildOne(db: Database) {
  return db.transaction().execute(async (tx) => {
    const key = (
      await sql<StreamKey>`SELECT * FROM relay.rebuild_queue
      ORDER BY queued_at LIMIT 1 FOR UPDATE SKIP LOCKED`.execute(tx)
    ).rows[0];
    if (!key) return false;
    const stream = await lockStream(tx, key);
    const cursor = stream.rebuild_version === decoderVersion ? BigInt(stream.rebuild_position) : 0n;
    const where = match(key);
    if (cursor >= BigInt(stream.processed)) {
      await sql`UPDATE relay.rebuild_queue SET queued_at=clock_timestamp() WHERE ${where}`.execute(tx);
      return false;
    }
    const generation = stream.generation + 1;
    if (cursor === 0n)
      await sql`DELETE FROM relay.game_session WHERE ${where} AND generation<>${stream.generation}`.execute(
        tx,
      );
    // Reuse space from the previous inactive generation or a failed attempt incrementally.
    await sql`DELETE FROM relay.performance WHERE ${where} AND batch_no=${String(cursor)}
      AND generation<>${stream.generation}`.execute(tx);
    const ok = await project(tx, key, String(cursor), generation, true);
    const position = String(ok ? cursor + 1n : cursor);
    const done = ok && position === stream.next_no;
    if (done) {
      await sql`UPDATE relay.batch SET status='done' WHERE ${where} AND status='error'`.execute(tx);
      await sql`UPDATE relay.stream SET generation=${generation},decoder_version=${decoderVersion},
        projected=next_no,errors=0,rebuilt_at=clock_timestamp() WHERE ${where}`.execute(tx);
    }
    await sql`UPDATE relay.stream SET rebuild_position=${position},rebuild_version=${decoderVersion},
      rebuild_state=${!ok ? 'failed' : done ? 'done' : 'running'} WHERE ${where}`.execute(tx);
    if (!ok || done) await sql`DELETE FROM relay.rebuild_queue WHERE ${where}`.execute(tx);
    else await sql`UPDATE relay.rebuild_queue SET queued_at=clock_timestamp() WHERE ${where}`.execute(tx);
    return true;
  });
}
