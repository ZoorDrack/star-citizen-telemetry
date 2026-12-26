import { sql } from 'kysely';
import { digest, type Database } from '../context.ts';
import { decodeBatch, frameType, schemaHash, timestamp, type Sample } from './codec.ts';

type Frame = {
  header?: { sequence?: string; gameTimeUnixMs?: string };
  game?: {
    debug?: {
      fps?: number;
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
  const base = { sample_index: index, captured_at: date(sample.capturedUnixMs) };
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
  if (sample.gap) return { ...base, gap_until: date(sample.gap.endUnixMs) };
  const frame = frameType.toObject(frameType.decode(sample.gameFrame!), {
    longs: String,
    defaults: true,
  }) as Frame;
  if (!frame.header || !frame.game) throw new Error('Incomplete game frame');
  const debug = frame.game.debug;
  return {
    ...base,
    game_at: date(frame.header.gameTimeUnixMs),
    frame_sequence: frame.header.sequence ?? '0',
    fps: debug?.fps,
    server_fps: debug?.server?.fps,
    frame_ms: debug?.frameTimeMs,
    ping_ms: debug?.network?.pingMs,
    loss_percent: debug?.network?.packetLossPercent,
  };
}

type Job = { job_id: string; owner_id: string; device_id: string; stream_id: string; batch_no: string };
export async function processOne(db: Database) {
  return db.transaction().execute(async (tx) => {
    const job = (
      await sql<Job>`SELECT * FROM relay.projection_job ORDER BY job_id LIMIT 1 FOR UPDATE SKIP LOCKED`.execute(
        tx,
      )
    ).rows[0];
    if (!job) return false;
    const { owner_id, device_id, stream_id, batch_no } = job;
    await sql`SELECT set_config('relay.owner_id',${owner_id},true)`.execute(tx);
    const where = sql`owner_id=${owner_id} AND device_id=${device_id} AND stream_id=${stream_id}`;
    const raw = (
      await sql<{ body: Buffer; body_sha256: Buffer }>`SELECT body,body_sha256 FROM relay.batch
      WHERE ${where} AND batch_no=${batch_no} AND status='pending' FOR UPDATE`.execute(tx)
    ).rows[0];
    if (!raw) throw new Error('Missing pending batch');
    let points;
    try {
      if (!digest(raw.body).equals(raw.body_sha256)) throw new Error('Checksum mismatch');
      const batch = decodeBatch(raw.body);
      if (!schemaHash.equals(batch.schemaSha256)) throw new Error('Unsupported SDK');
      points = batch.samples.map(point);
    } catch {
      // Bad input is permanent. SQL errors below instead roll the entire job back.
      points = null;
    }
    if (points?.length) {
      await sql`INSERT INTO relay.performance(owner_id,device_id,stream_id,batch_no,decoder_version,
        sample_index,captured_at,game_at,frame_sequence,fps,server_fps,frame_ms,ping_ms,loss_percent,
        cpu_percent,gpu_percent,cpu_celsius,gpu_celsius,gap_until)
        SELECT ${owner_id},${device_id},${stream_id},${batch_no},1,p.*
        FROM jsonb_to_recordset(${JSON.stringify(points)}::jsonb) AS p(
          sample_index int,captured_at timestamptz,game_at timestamptz,frame_sequence numeric,
          fps real,server_fps real,frame_ms real,ping_ms real,loss_percent real,
          cpu_percent real,gpu_percent real,cpu_celsius real,gpu_celsius real,gap_until timestamptz)
        ON CONFLICT DO NOTHING`.execute(tx);
    }
    await sql`UPDATE relay.batch SET status=${points ? 'done' : 'error'} WHERE ${where} AND batch_no=${batch_no}`.execute(
      tx,
    );
    await sql`UPDATE relay.stream SET projected=projected+${points ? 1 : 0}, errors=errors+${points ? 0 : 1} WHERE ${where}`.execute(
      tx,
    );
    await sql`DELETE FROM relay.projection_job WHERE job_id=${job.job_id}`.execute(tx);
    return true;
  });
}
