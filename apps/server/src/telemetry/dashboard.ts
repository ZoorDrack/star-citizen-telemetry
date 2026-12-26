import { sql } from 'kysely';
import { asOwner, type Database } from '../context.ts';

export type WindowQuery = { ref?: string; seconds?: string };
type StreamInfo = {
  ref: string;
  name: string;
  simulator: boolean;
  startedAt: Date;
  receivedAt: Date;
  batches: string;
  projected: string;
  errors: string;
  samples: string;
  bytes: string;
  closed: boolean;
};

// A reference identifies one stream, including when two devices pick the same UUID.
export async function snapshot(
  db: Database,
  owner: string,
  query: WindowQuery,
  simulator: string | null,
  previous?: string,
) {
  return asOwner(
    db,
    owner,
    async (tx) => {
      const refs = await sql<StreamInfo>`
      SELECT s.ref,d.name,d.simulator,s.started_at AS "startedAt", s.received_at AS "receivedAt",
        s.next_no AS batches,s.projected,s.errors,s.samples,s.raw_bytes AS bytes,s.closed
      FROM relay.stream s JOIN relay.device d USING (owner_id,device_id)
      WHERE s.owner_id=${owner}
      ORDER BY (s.ref=${query.ref ?? null}::uuid) DESC,s.received_at DESC LIMIT 100`.execute(tx);
      const streams = refs.rows;
      const selected = query.ref ? streams.find((s) => s.ref === query.ref) : streams[0];
      const revision = JSON.stringify([streams, simulator]);
      if (revision === previous) return;
      const seconds = Number(query.seconds ?? 60);
      const bucket = Math.max(1, seconds / 300) * 1000;
      const points = selected
        ? (
            await sql`
      WITH source AS (
        SELECT owner_id,device_id,stream_id FROM relay.stream WHERE ref=${selected.ref}
      ), latest AS (
        SELECT date_bin(${bucket} * interval '1 millisecond',p.captured_at, timestamptz 'epoch') AS t
        FROM source JOIN relay.performance p USING(owner_id,device_id,stream_id)
        WHERE decoder_version=1 ORDER BY p.captured_at DESC LIMIT 1
      ), bins AS (
        SELECT date_bin(${bucket} * interval '1 millisecond',captured_at, timestamptz 'epoch') AS t,
          avg(fps) fps, avg(server_fps) srv, avg(ping_ms) ping, avg(loss_percent) loss, avg(frame_ms) frame,
          avg(cpu_percent) cpu, avg(gpu_percent) gpu, avg(cpu_celsius) cpu_temp, avg(gpu_celsius) gpu_temp,
          bool_or(gap_until IS NOT NULL) AS gap
        FROM source JOIN relay.performance USING(owner_id,device_id,stream_id)
        WHERE decoder_version=1 AND captured_at >= (SELECT t FROM latest) - ${seconds * 1000 - bucket} * interval '1 millisecond'
        GROUP BY 1
      )
      SELECT (extract(epoch FROM t)*1000)::float8 AS time, fps,srv,ping,loss,frame,cpu,gpu,cpu_temp,gpu_temp,gap
      FROM bins ORDER BY t`.execute(tx)
          ).rows
        : [];
      return {
        revision,
        data: {
          streams,
          ref: selected?.ref ?? null,
          simulator,
          points,
          bucket,
          seconds,
          serverTime: Date.now(),
        },
      };
    },
    true,
  );
}
