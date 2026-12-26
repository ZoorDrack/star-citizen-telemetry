import { randomUUID } from 'node:crypto';
import { zstdCompressSync } from 'node:zlib';
import assert from 'node:assert/strict';
import test from 'node:test';
import { decodeBatch, encodeBatch } from '../src/telemetry/codec.ts';
import { syntheticBatch } from '../src/telemetry/synthetic.ts';

test('envelope preserves zero, large counters, gaps and a closing empty batch', () => {
  const input = decodeBatch(syntheticBatch(randomUUID(), 0, Date.now()));
  assert.equal(
    input.schemaSha256.toString('hex'),
    'ab92e6493377bb205d7189958edb0ccff2feff5d42de4e7008f0e6544e5c32f1',
  );
  const batch = {
    ...input,
    batchNo: '9007199254740993',
    samples: [
      { capturedUnixMs: '900', hardware: { cpuPercent: 0 } },
      { capturedUnixMs: '950', gap: { reason: 2, endUnixMs: '999' } },
    ],
  };
  assert.deepEqual(decodeBatch(encodeBatch(batch)), batch);
  const emptyFrame = { ...input, samples: [{ capturedUnixMs: '1', gameFrame: Buffer.alloc(0) }] };
  assert.deepEqual(decodeBatch(encodeBatch(emptyFrame)), emptyFrame);
  assert.equal(decodeBatch(encodeBatch({ ...input, samples: [], finalBatch: true })).samples.length, 0);
});
test('reject trailing data, multiple Zstd frames, bombs and invalid samples', () => {
  const valid = syntheticBatch(randomUUID(), 0, Date.now());
  const bad = decodeBatch(valid);
  for (const bytes of [
    Buffer.concat([valid, valid]),
    Buffer.concat([valid, Buffer.alloc(1)]),
    valid.subarray(0, -1),
    zstdCompressSync(Buffer.alloc(8388609)),
    encodeBatch({ ...bad, samples: [] }),
    encodeBatch({ ...bad, samples: [{ capturedUnixMs: '1' }] }),
    encodeBatch({ ...bad, samples: Array(513).fill(bad.samples[0]) }),
    encodeBatch({ ...bad, samples: [{ capturedUnixMs: '253402300800000', hardware: { gpuPercent: 1 } }] }),
    encodeBatch({ ...bad, samples: [{ capturedUnixMs: '7', hardware: { gpuPercent: 101 } }] }),
    encodeBatch({ ...bad, samples: [{ capturedUnixMs: '7', gap: { reason: 2, endUnixMs: '1' } }] }),
    encodeBatch({
      ...bad,
      samples: [{ capturedUnixMs: '7', gameFrame: Buffer.from([1]), hardware: { cpuPercent: 50 } }],
    }),
  ])
    assert.throws(() => decodeBatch(bytes));
});
