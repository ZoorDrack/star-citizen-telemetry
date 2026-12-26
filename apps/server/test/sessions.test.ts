import assert from 'node:assert/strict';
import test from 'node:test';
import { observe, type Observation } from '../src/telemetry/sessions.ts';
import { validWindow } from '../src/telemetry/dashboard.ts';

const at = (ms: number) => new Date(ms).toISOString();
const frame = (ms: number, seq: string, state = 3): Observation => ({
  sample_index: 0,
  captured_at: at(ms),
  frame_sequence: seq,
  game_state: state,
});

test('InGame time spans batches, skips repeats, loading, gaps, timeouts and missing batches', () => {
  const first = observe(
    undefined,
    [frame(100, '1', 1), frame(500, '2'), frame(1000, '3'), frame(1800, '3')],
    false,
  );
  assert.equal(first.length, 1);
  assert.equal(first[0].played_ms, '500');
  const next = observe(
    first[0],
    [
      frame(2000, '4'),
      frame(3000, '5', 2),
      frame(4000, '6'),
      { sample_index: 1, captured_at: at(4100), gap_until: at(4600) },
      frame(4700, '7'),
      frame(10700, '8'),
      frame(10750, '9'),
    ],
    false,
  );
  assert.equal(next[0].played_ms, '1550');
  const paused = observe(next[0], null, false);
  const done = observe(paused[0], [frame(11200, '10')], true);
  assert.equal(done[0].played_ms, '1550');
  assert.equal(done[0].end_reason, 'final');
});

test('menu and sequence rollback split a stream even above Number.MAX_SAFE_INTEGER', () => {
  const frames = [
    frame(1, '9007199254740993'),
    frame(2, '9007199254740992'),
    frame(3, '9007199254740994', 1),
    frame(4, '1'),
  ];
  const sessions = observe(undefined, frames, true);
  assert.deepEqual(
    sessions.map((x) => x.end_reason),
    ['restart', 'menu', 'final'],
  );
  assert.deepEqual(
    frames.map((x) => x.session_no),
    ['1', '2', undefined, '3'],
  );
});

test('fixed time and relative windows cannot be mixed', () => {
  assert.ok(validWindow({ seconds: '60' }));
  assert.ok(validWindow({ ref: 'sample', from: '1', to: '2' }));
  assert.ok(!validWindow({ from: '1', to: '2' }));
  assert.ok(!validWindow({ ref: 'sample', from: '2', to: '2' }));
  assert.ok(!validWindow({ ref: 'sample', from: '1', to: '2', seconds: '60' }));
  assert.ok(!validWindow({ ref: 'sample', from: '1' }));
  assert.ok(!validWindow({ ref: 'sample', to: '1' }));
  assert.ok(!validWindow({ session: '1' }));
});
