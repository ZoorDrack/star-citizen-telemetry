import { decoderVersion } from './sessions.ts';
import { sql } from 'kysely';
import { createHash } from 'node:crypto';
import { asOwner, digest, type Database } from '../context.ts';
import type { Batch } from './codec.ts';

export type Source = { owner: string; device: string; keyHash: Buffer };
export class IngestError extends Error {
  status: number;
  expected?: string;
  constructor(status: number, code: string, expected?: string) {
    super(code);
    this.status = status;
    this.expected = expected;
  }
}

export async function resolveDevice(db: Database, authorization?: string): Promise<Source | undefined> {
  const key = /^Bearer (rld_[0-9a-f]{64})$/.exec(authorization ?? '')?.[1];
  if (!key) return;
  const keyHash = digest(key);
  return db.transaction().execute(async (tx) => {
    await sql`SELECT set_config('relay.device_hash', ${keyHash.toString('hex')}, true)`.execute(tx);
    const result = await sql<{ owner: string; device: string }>`
      SELECT owner_id AS owner, device_id AS device FROM relay.device
      WHERE token_hash=${keyHash} AND paired_at IS NOT NULL AND revoked_at IS NULL AND NOT simulator`.execute(
      tx,
    );
    if (result.rows[0]) return { ...result.rows[0], keyHash };
  });
}

type Stream = {
  ref: string;
  next_no: string;
  closed: boolean;
  desktop_version: string;
  schema_sha256: Buffer;
  game_build: string | null;
};

export async function persist(db: Database, source: Source, batch: Batch, body: Buffer, quota: bigint) {
  const { owner, device, keyHash } = source;
  const { streamId, batchNo, desktopVersion, schemaSha256, gameBuild } = batch;
  const where = sql`owner_id=${owner} AND device_id=${device} AND stream_id=${streamId}`;
  const ack = { stream_id: streamId, batch_no: batchNo, sha256: digest(body).toString('hex') };
  return asOwner(db, owner, async (tx) => {
    const active = await sql`SELECT 1 FROM relay.device WHERE owner_id=${owner} AND device_id=${device}
      AND token_hash=${keyHash} AND paired_at IS NOT NULL AND revoked_at IS NULL FOR SHARE`.execute(tx);
    if (!active.rows.length) throw new IngestError(401, 'unauthorized');
    if (batchNo === '0') {
      await sql`INSERT INTO relay.stream(owner_id,device_id,stream_id,desktop_version,schema_sha256,game_build,decoder_version)
        VALUES (${owner},${device},${streamId},${desktopVersion},${schemaSha256},${gameBuild ?? null},${decoderVersion})
        ON CONFLICT(owner_id,device_id,stream_id) DO NOTHING`.execute(tx);
    }
    const stream = (
      await sql<Stream>`SELECT ref,next_no,closed,desktop_version,schema_sha256,game_build
      FROM relay.stream WHERE ${where} FOR UPDATE`.execute(tx)
    ).rows[0];
    if (!stream) throw new IngestError(409, 'out_of_order', '0');
    if (BigInt(batchNo) < BigInt(stream.next_no)) {
      const previous =
        await sql`SELECT 1 FROM relay.batch WHERE ${where} AND batch_no=${batchNo} AND body=${body}`.execute(
          tx,
        );
      if (!previous.rows.length) throw new IngestError(409, 'conflict');
      return { ack, ref: stream.ref, created: false };
    }
    if (stream.closed) throw new IngestError(409, 'closed');
    if (stream.next_no !== batchNo) throw new IngestError(409, 'out_of_order', stream.next_no);
    if (
      stream.desktop_version !== desktopVersion ||
      !stream.schema_sha256.equals(schemaSha256) ||
      stream.game_build !== (gameBuild ?? null)
    )
      throw new IngestError(409, 'conflict');
    const limit = quota.toString();
    const usage = await sql`UPDATE relay.account SET raw_bytes=raw_bytes+${body.length}
      WHERE owner_id=${owner} AND (${limit}::bigint=0 OR raw_bytes+${body.length}<=${limit}::bigint)
      RETURNING owner_id`.execute(tx);
    if (!usage.rows.length) throw new IngestError(507, 'quota_exceeded');
    await sql`INSERT INTO relay.batch(owner_id,device_id,stream_id,batch_no,body,sample_count,final_batch)
      VALUES (${owner},${device},${streamId},${batchNo},${body},${batch.samples.length},${batch.finalBatch ?? false})`.execute(
      tx,
    );
    await sql`INSERT INTO relay.projection_job(owner_id,device_id,stream_id,batch_no)
      VALUES (${owner},${device},${streamId},${batchNo})`.execute(tx);
    await sql`UPDATE relay.stream SET next_no=next_no+1, closed=${batch.finalBatch ?? false},
      raw_bytes=raw_bytes+${body.length},samples=samples+${batch.samples.length},received_at=clock_timestamp()
      WHERE ${where}`.execute(tx);
    return { ack, ref: stream.ref, created: true };
  });
}

type Archive = { device_id: string; stream_id: string; next_no: string; closed: boolean };
export async function archiveInfo(db: Database, owner: string, ref: string) {
  return asOwner(
    db,
    owner,
    async (tx) =>
      (
        await sql<Archive>`
    SELECT device_id,stream_id,next_no,closed FROM relay.stream WHERE ref=${ref}`.execute(tx)
      ).rows[0],
  );
}

// Closed batches are immutable. Fetch one at a time so a slow download never
// occupies a database connection between writes or buffers the whole archive.
export async function* archive(db: Database, owner: string, stream: Archive) {
  const hash = createHash('sha256');
  const header = Buffer.alloc(18);
  header.write('RELAYRAW');
  header.writeUInt16BE(1, 8);
  const count = BigInt(stream.next_no);
  header.writeBigUInt64BE(count, 10);
  hash.update(header);
  yield header;
  for (let n = 0n; n < count; n++) {
    const item = await asOwner(
      db,
      owner,
      async (tx) =>
        (
          await sql<{ body: Buffer; body_sha256: Buffer; final_batch: boolean }>`
      SELECT body,body_sha256,final_batch FROM relay.batch
      WHERE device_id=${stream.device_id} AND stream_id=${stream.stream_id} AND batch_no=${n.toString()}`.execute(
            tx,
          )
        ).rows[0],
    );
    if (!item || !digest(item.body).equals(item.body_sha256) || item.final_batch !== (n === count - 1n))
      throw new Error('Archive integrity failure');
    const size = Buffer.alloc(4);
    size.writeUInt32BE(item.body.length);
    hash.update(size).update(item.body_sha256).update(item.body);
    yield size;
    yield item.body_sha256;
    yield item.body;
  }
  yield hash.digest();
}
