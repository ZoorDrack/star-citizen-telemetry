import { sql } from 'kysely';
import { asOwner, type Database } from '../context.ts';
import { decoderVersion, streamSource } from './sessions.ts';

export type WindowQuery = { ref?: string; seconds?: string; from?: string; to?: string; session?: string };
export function validWindow(q: WindowQuery) {
  if (q.session && (!q.ref || BigInt(q.session) > 9223372036854775807n)) return false;
  if (q.from === undefined && q.to === undefined) return true;
  const start = Number(q.from),
    end = Number(q.to);
  return !q.seconds && !!q.ref && start >= 0 && start < end && end <= 253402300800000;
}

function customBucket(duration: number) {
  // Never send more than 480 buckets, even for multi-day or sparse recordings.
  if (duration < 10000) return Math.max(1, Math.ceil(duration / 480 / 50)) * 50;
  return Math.ceil(duration / 480000) * 1000;
}

type StreamInfo = {
  ref: string;
  name: string;
  simulator: boolean;
  source: 'demo' | 'game' | 'device';
  startedAt: Date;
  receivedAt: Date;
  batches: string;
  projected: string;
  errors: string;
  samples: string;
  bytes: string;
  closed: boolean;
  generation: number;
  version: number;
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
      SELECT s.ref,d.name,d.simulator,${streamSource} AS source,s.started_at AS "startedAt", s.received_at AS "receivedAt",
        s.next_no AS batches,s.projected,s.errors,s.samples,s.raw_bytes AS bytes,s.closed,
        s.generation,s.decoder_version AS version,s.rebuild_state AS "rebuildState",
        s.rebuild_position AS "rebuildPosition",s.rebuilt_at AS "rebuiltAt"
      FROM relay.stream s JOIN relay.device d USING (owner_id,device_id)
      WHERE s.owner_id=${owner}
      ORDER BY (s.ref=${query.ref ?? null}::uuid) DESC,s.received_at DESC,s.ref LIMIT 100`.execute(tx);
      const streams = refs.rows;
      const selected = query.ref ? streams.find((s) => s.ref === query.ref) : streams[0];
      const revision = JSON.stringify([streams, simulator]);
      if (revision === previous) return;
      const from = query.from === undefined ? null : Number(query.from);
      const to = query.to === undefined ? null : Number(query.to);
      const duration = from !== null && to !== null ? to - from : Number(query.seconds ?? 60) * 1000;
      const bucket = from !== null ? customBucket(duration) : Math.max(1, duration / 300000) * 1000;
      const source = sql`SELECT owner_id,device_id,stream_id,generation FROM relay.stream WHERE ref=${selected?.ref ?? null}`;
      const extent = selected
        ? (
            await sql<{ start: Date | null; end: Date | null }>`
        SELECT min(captured_at) AS start,max(captured_at) AS end FROM relay.performance
        WHERE (owner_id,device_id,stream_id,generation) = (${source})`.execute(tx)
          ).rows[0]
        : null;
      const latest = extent?.end?.getTime();
      const start =
        from ?? (latest === undefined ? null : Math.floor(latest / bucket) * bucket - duration + bucket);
      const points =
        selected && start !== null
          ? (
              await sql`
        SELECT (extract(epoch FROM date_bin(${bucket} * interval '1 millisecond',captured_at,
          ${new Date(start).toISOString()}::timestamptz))*1000)::float8 AS time,
          avg(fps) fps, avg(server_fps) srv, avg(ping_ms) ping, avg(loss_percent) loss,
          avg(frame_ms) frame,avg(gpu_ms) gpu_frame,
          avg(cpu_percent) cpu, avg(gpu_percent) gpu, avg(cpu_celsius) cpu_temp, avg(gpu_celsius) gpu_temp,
          bool_or(gap_until IS NOT NULL) AS gap
        FROM relay.performance
        WHERE (owner_id,device_id,stream_id,generation) = (${source})
          AND captured_at>=${new Date(start).toISOString()}::timestamptz
          ${to !== null && to < 253402300800000 ? sql`AND captured_at<${new Date(to).toISOString()}::timestamptz` : sql``}
          ${query.session ? sql`AND session_no=${query.session}` : sql``}
        GROUP BY 1 ORDER BY 1`.execute(tx)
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
          seconds: duration / 1000,
          from,
          to,
          extent,
          decoderVersion,
          serverTime: Date.now(),
        },
      };
    },
    true,
  );
}
