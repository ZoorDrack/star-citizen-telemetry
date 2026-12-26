import { sql } from 'kysely';
import { asOwner, type Database } from '../context.ts';

export const decoderVersion = 2;

// Presentation only. Client-supplied versions must never grant access to data.
export const streamSource = sql`CASE
  WHEN d.simulator OR s.game_build='SYNTHETIC' THEN 'demo'
  WHEN s.desktop_version LIKE 'relay-windows/%' THEN 'game'
  ELSE 'device' END`;
export type StreamKey = { owner_id: string; device_id: string; stream_id: string };
export type Observation = {
  sample_index: number;
  captured_at: string;
  frame_sequence?: string;
  game_state?: number;
  gap_until?: string;
  session_no?: string;
};

type Session = {
  session_no: string;
  started_at: Date;
  last_at: Date;
  played_ms: string;
  previous_ms: number | null;
  last_sequence: string;
  end_reason: 'menu' | 'restart' | 'final' | null;
};

// Source order is (batch_no, sample_index). The SDK clock and sequence can reset.
// Only contiguous, confirmed InGame time contributes, as in Desktop PlaytimeTracker.
export function observe(previous: Session | undefined, points: Observation[] | null, final: boolean) {
  let n = BigInt(previous?.session_no ?? 0);
  let active = previous?.end_reason == null ? previous : undefined;
  const changed: Session[] = active ? [active] : [];
  if (!points && active) active.previous_ms = null;
  for (const point of points ?? []) {
    if (point.gap_until && active) active.previous_ms = null;
    const sequence = point.frame_sequence;
    if (sequence !== undefined && sequence !== active?.last_sequence) {
      const state = point.game_state;
      if (active && (state === 1 || BigInt(sequence) < BigInt(active.last_sequence))) {
        active.end_reason = state === 1 ? 'menu' : 'restart';
        active = undefined;
      }
      if (state === 3) {
        const at = new Date(point.captured_at);
        if (!active) {
          active = {
            session_no: String(++n),
            started_at: at,
            last_at: at,
            played_ms: '0',
            previous_ms: null,
            last_sequence: sequence,
            end_reason: null,
          };
          changed.push(active);
        }
        const ms = at.getTime();
        const delta = ms - (active.previous_ms ?? ms);
        if (delta > 0 && delta < 6000) active.played_ms = String(BigInt(active.played_ms) + BigInt(delta));
        active.previous_ms = ms;
        if (at < active.started_at) active.started_at = at;
        if (at > active.last_at) active.last_at = at;
      } else if (active) active.previous_ms = null;
      if (active) active.last_sequence = sequence;
    }
    if (active) point.session_no = active.session_no;
  }
  if (active && final) active.end_reason = 'final';
  return changed;
}

export async function recordSessions(
  tx: Database,
  key: StreamKey,
  generation: number,
  points: Observation[] | null,
  final: boolean,
) {
  const { owner_id, device_id, stream_id } = key;
  const previous = (
    await sql<Session>`SELECT session_no,started_at,last_at,played_ms,
      previous_ms::float8,last_sequence,end_reason FROM relay.game_session
    WHERE owner_id=${owner_id} AND device_id=${device_id} AND stream_id=${stream_id}
      AND generation=${generation} ORDER BY session_no DESC LIMIT 1`.execute(tx)
  ).rows[0];
  const sessions = observe(previous, points, final);
  if (!sessions.length) return;
  await sql`INSERT INTO relay.game_session(owner_id,device_id,stream_id,generation,session_no,started_at,
      last_at,played_ms,previous_ms,last_sequence,end_reason)
    SELECT ${owner_id},${device_id},${stream_id},${generation},s.*
    FROM jsonb_to_recordset(${JSON.stringify(sessions)}::jsonb) AS s(
      session_no bigint,started_at timestamptz,last_at timestamptz,played_ms bigint,
      previous_ms bigint,last_sequence numeric,end_reason text)
    ON CONFLICT (owner_id,device_id,stream_id,generation,session_no) DO UPDATE
    SET started_at=excluded.started_at, last_at=excluded.last_at, played_ms=excluded.played_ms,
      previous_ms=excluded.previous_ms,last_sequence=excluded.last_sequence,end_reason=excluded.end_reason`.execute(
    tx,
  );
}

export async function history(db: Database, owner: string, page: number) {
  return asOwner(db, owner, async (tx) => {
    const result = await sql`
      SELECT s.ref,d.name,d.simulator,${streamSource} AS source,g.session_no AS "session", g.started_at AS "start",
        g.last_at AS "end",g.played_ms AS "playedMs",g.end_reason AS "endReason",
        s.received_at AS "receivedAt",s.closed,s.decoder_version AS "version",
        s.rebuild_state AS "rebuildState",s.errors
      FROM relay.game_session g JOIN relay.stream s USING(owner_id,device_id,stream_id,generation)
      JOIN relay.device d USING(owner_id,device_id)
      WHERE g.owner_id=${owner}
      ORDER BY g.started_at DESC,g.stream_id,g.session_no,g.device_id
      LIMIT 21 OFFSET ${page * 20}`.execute(tx);
    return { sessions: result.rows.slice(0, 20), hasMore: result.rows.length > 20, serverTime: Date.now() };
  });
}
