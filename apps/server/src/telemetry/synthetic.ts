import { randomBytes, randomUUID } from 'node:crypto';
import { sql } from 'kysely';
import { asOwner, type Database } from '../context.ts';
import { decodeBatch, encodeBatch, frameType, schemaHash, type Sample } from './codec.ts';
import { persist, type Source } from './store.ts';

export function syntheticBatch(
  streamId: string,
  batchNo: number,
  startMs: number,
  seconds = 1,
  finalBatch = false,
) {
  const samples: Sample[] = [];
  const wave = (n: number) => Math.sin(n);
  const round = (v: number) => Math.round(v * 10) / 10;
  for (let offset = 0; offset < seconds; offset++) {
    const time = startMs + offset * 1000;
    const t = time / 1000;
    const busy = Math.pow(Math.max(0, wave(t * 0.173)), 8);
    const fps = round(82 + 10 * wave(t * 0.22) + 5 * wave(t * 1.8) + 3 * wave(t * 2.7) - 32 * busy);
    const debug = {
      fps,
      frameTimeMs: round(1000 / fps),
      gpuMs: round((1000 / fps) * (0.8 + 0.1 * wave(t * 0.38))),
      server: { fps: round(13 + 2 * wave(t * 0.41) + wave(t * 1.2) - 4 * busy) },
      network: {
        pingMs: round(36 + 4 * wave(t * 0.29) + 6 * wave(t * 2.2) + 46 * busy),
        packetLossPercent: round(1.8 * busy),
      },
    };
    for (let i = 0; i < 20; i++) {
      const at = time + i * 50;
      const frame = frameType.fromObject({
        header: { sequence: String(Math.floor(at / 50)), gameTimeUnixMs: String(at) },
        game: { state: 3, debug },
      });
      samples.push({ capturedUnixMs: String(at), gameFrame: frameType.encode(frame).finish() });
    }
    samples.push({
      capturedUnixMs: String(time + 950),
      hardware: {
        cpuPercent: round(57 + 9 * wave(t * 0.43) + 5 * wave(t * 1.4) + 21 * busy),
        gpuPercent: round(88 + 5 * wave(t * 0.38) + 4 * wave(t * 2.6) - 12 * busy),
        cpuCelsius: round(64 + 4 * wave(t * 0.19) + 4 * busy),
        gpuCelsius: round(71 + 3 * wave(t * 0.2)),
      },
    });
  }
  return encodeBatch({
    formatVersion: 1,
    desktopVersion: 'relay-simulator/1',
    gameBuild: 'SYNTHETIC',
    schemaSha256: schemaHash,
    streamId,
    batchNo: String(batchNo),
    samples,
    finalBatch,
  });
}

type Run = {
  stream: string;
  ref?: string;
  source: Source;
  next: number;
  time: number;
  timer?: NodeJS.Timeout;
  writing?: Promise<void>;
  stopping?: boolean;
};

export class Simulator {
  db: Database;
  quota: bigint;
  runs = new Map<string, Run>();
  constructor(db: Database, quota: bigint) {
    this.db = db;
    this.quota = quota;
  }
  async write(run: Run, seconds: number, final = false) {
    const body = syntheticBatch(run.stream, run.next, run.time, seconds, final);
    const { ref } = await persist(this.db, run.source, decodeBatch(body), body, this.quota);
    run.ref = ref;
    run.next++;
    run.time += seconds * 1000;
  }
  schedule(run: Run) {
    if (run.stopping) return;
    run.timer = setTimeout(
      async () => {
        const owner = run.source.owner;
        try {
          if (run.next > 900) {
            await this.stop(owner);
            return;
          }
          run.writing = this.write(run, 1);
          await run.writing;
          this.schedule(run);
        } catch {
          this.runs.delete(owner);
          console.error('Simulator paused after a write failure');
        }
      },
      Math.max(10, run.time + 1000 - Date.now()),
    );
  }
  async start(owner: string) {
    const source = await asOwner(this.db, owner, async (tx) => {
      await sql`INSERT INTO relay.device(owner_id,device_id,token_hash,paired_at,simulator,name)
        VALUES (${owner},gen_random_uuid(),${randomBytes(32)},now(),true,'Симулятор Relay')
        ON CONFLICT(owner_id) WHERE simulator DO NOTHING`.execute(tx);
      return (
        await sql<Source>`SELECT owner_id AS owner,device_id AS device, token_hash AS "keyHash"
        FROM relay.device WHERE owner_id=${owner} AND simulator`.execute(tx)
      ).rows[0];
    });
    if (this.runs.has(owner)) return;
    // Seed 20 seconds in one packet, then follow the real clock at one batch/s.
    const run: Run = {
      source,
      stream: randomUUID(),
      next: 0,
      time: Math.floor(Date.now() / 1000) * 1000 - 20000,
    };
    this.runs.set(owner, run);
    try {
      run.writing = this.write(run, 20);
      await run.writing;
      this.schedule(run);
      return run.ref;
    } catch (e) {
      this.runs.delete(owner);
      throw e;
    }
  }
  async stop(owner: string) {
    const run = this.runs.get(owner);
    if (!run || run.stopping) return;
    run.stopping = true;
    clearTimeout(run.timer);
    try {
      await run.writing;
      await this.write(run, 0, true);
      return run.ref;
    } finally {
      this.runs.delete(owner);
    }
  }
}
