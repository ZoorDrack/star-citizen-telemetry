import { readFileSync } from 'node:fs';
import { constants, zstdCompressSync, zstdDecompressSync } from 'node:zlib';
import protobuf from 'protobufjs';
import { digest } from '../context.ts';

export const mediaType = 'application/vnd.relay.batch.v1+zstd';
export const maxBody = 4 * 1024 * 1024;
const maxDecoded = 2 * maxBody;
const repo = new URL('../../../../', import.meta.url);
const sdk = new URL('third_party/sc-sdk/proto/sc/game/telemetry/v1/', repo);
const types = readFileSync(new URL('types.proto', sdk));
const api = readFileSync(new URL('api.proto', sdk));
export const schemaHash = digest(Buffer.concat([api, types]));
const root = new protobuf.Root();
for (const source of [types, api, readFileSync(new URL('docs/platform/relay.proto', repo))]) {
  protobuf.parse(source.toString(), root);
}
root.resolveAll();
const envelope = root.lookupType('relay.ingest.v1.Batch');
export const frameType = root.lookupType('sc.game.telemetry.v1.TelemetryStreamResponse');

export type Sample = {
  capturedUnixMs: string;
  gameFrame?: Uint8Array;
  hardware?: { cpuPercent?: number; gpuPercent?: number; cpuCelsius?: number; gpuCelsius?: number };
  gap?: { reason: number; lostSamples?: string; endUnixMs: string };
};
export type Batch = {
  formatVersion: number;
  streamId: string;
  batchNo: string;
  desktopVersion: string;
  schemaSha256: Buffer;
  gameBuild?: string;
  samples: Sample[];
  finalBatch?: boolean;
};

export function encodeBatch(batch: Batch) {
  return zstdCompressSync(envelope.encode(envelope.fromObject(batch)).finish());
}

function requireValid(value: unknown): asserts value {
  if (!value) throw new Error('Invalid telemetry envelope');
}

// Node's decompressor accepts concatenated frames. Check the Zstd frame boundary
// before decompression, including single-segment content size and checksum.
function checkFrame(data: Buffer) {
  requireValid(data.length <= maxBody && data.readUInt32LE(0) === 0xfd2fb528);
  const flags = data[4];
  requireValid((flags & 0x1f) === (flags & 4)); // no dictionary or reserved bits
  const single = !!(flags & 32);
  let pos = single ? 5 : 6;
  const sizeBytes = [single ? 1 : 0, 2, 4, 8][flags >>> 6];
  if (sizeBytes) {
    const size = sizeBytes === 8 ? Number(data.readBigUInt64LE(pos)) : data.readUIntLE(pos, sizeBytes);
    requireValid(size + (sizeBytes === 2 ? 256 : 0) <= maxDecoded);
    pos += sizeBytes;
  }
  for (;;) {
    const header = data.readUIntLE(pos, 3);
    const type = (header >>> 1) & 3;
    requireValid(type !== 3);
    pos += 3 + (type === 1 ? 1 : header >>> 3);
    if (header & 1) break;
  }
  requireValid(pos + (flags & 4) === data.length);
}

// Bound repeated messages before allocating a decoded array. Check the oneof on
// the wire because Protobuf readers can silently keep only the final value.
function checkSamples(bytes: Uint8Array) {
  const reader = protobuf.Reader.create(bytes);
  let count = 0;
  while (reader.pos < reader.len) {
    const tag = reader.uint32();
    requireValid(tag >>> 3);
    if (tag >>> 3 !== 7) {
      reader.skipType(tag & 7);
      continue;
    }
    requireValid(tag === 58 && ++count <= 512);
    const inner = protobuf.Reader.create(reader.bytes());
    let payloads = 0;
    while (inner.pos < inner.len) {
      const key = inner.uint32();
      requireValid(key >>> 3);
      if ([2, 3, 4].includes(key >>> 3)) {
        requireValid((key & 7) === 2);
        payloads++;
      }
      inner.skipType(key & 7);
    }
    requireValid(payloads === 1);
  }
}

function version(s: string) {
  return s && !s.includes('\0') && !s.includes('\ufffd') && Buffer.byteLength(s) <= 128;
}
// Extended ISO years start with a sign, which PostgreSQL cannot import as timestamptz.
export function timestamp(ms: string) {
  return Number.isSafeInteger(Number(ms)) && Number(ms) > 0 && Number(ms) <= 253402300799999;
}
export function decodeBatch(body: Buffer): Batch {
  checkFrame(body);
  const raw = zstdDecompressSync(body, {
    maxOutputLength: maxDecoded,
    params: { [constants.ZSTD_d_windowLogMax]: 23 },
  });
  checkSamples(raw);
  const batch = envelope.toObject(envelope.decode(raw), { longs: String, arrays: true }) as Batch;
  requireValid(
    batch.formatVersion === 1 &&
      /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/.test(batch.streamId),
  );
  requireValid(
    batch.batchNo != null && BigInt(batch.batchNo) >= 0n && BigInt(batch.batchNo) < 9223372036854775807n,
  );
  requireValid(version(batch.desktopVersion) && (batch.gameBuild === undefined || version(batch.gameBuild)));
  requireValid(batch.schemaSha256?.length === 32 && (batch.samples.length || batch.finalBatch));
  for (const s of batch.samples) {
    requireValid(timestamp(s.capturedUnixMs));
    if (s.hardware) {
      const entries = Object.entries(s.hardware);
      requireValid(
        entries.length &&
          entries.every(
            ([key, v]) => Number.isFinite(v) && (!key.endsWith('Percent') || (v >= 0 && v <= 100)),
          ),
      );
    } else if (s.gap) {
      requireValid(
        [1, 2, 3, 4].includes(s.gap.reason) &&
          timestamp(s.gap.endUnixMs) &&
          BigInt(s.gap.endUnixMs) >= BigInt(s.capturedUnixMs),
      );
      requireValid(s.gap.lostSamples == null || BigInt(s.gap.lostSamples) > 0n);
    } else {
      // A present, zero-length Protobuf message differs from a missing oneof.
      // Even malformed SDK payloads must reach RAW before projection.
      requireValid(s.gameFrame instanceof Uint8Array);
    }
  }
  return batch;
}
