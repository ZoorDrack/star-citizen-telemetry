// Exercise pairing inside the API container, without connecting to a game.
import { setTimeout as wait } from 'node:timers/promises';

import { randomUUID } from 'node:crypto';
import { syntheticBatch } from './telemetry/synthetic.ts';
import { mediaType } from './telemetry/codec.ts';
import { digest } from './context.ts';

const duration = Number(process.argv[3] ?? 0);
if (!Number.isInteger(duration) || duration < 0 || duration > 3600)
  throw new Error('Duration must be 0–3600 seconds');
const base = 'http://127.0.0.1:3000/v1/';
const start = await fetch(base + 'pairings', {
  method: 'POST',
  headers: { 'Content-Type': 'application/json' },
  body: JSON.stringify({ name: process.argv[2] ?? 'Relay Test' }),
});
if (!start.ok) throw new Error('Pairing unavailable: ' + start.status);
const { code, pollToken, interval, expiresIn } = await start.json();
console.log('Откройте', process.env.RELAY_ORIGIN, 'и подтвердите код', code);
const end = Date.now() + expiresIn * 1000;
while (Date.now() < end) {
  await wait(interval * 1000);
  const poll = await fetch(base + 'pairings/poll', {
    method: 'POST',
    headers: { Authorization: 'Bearer ' + pollToken },
  });
  if (poll.status === 202) continue;
  if (poll.status !== 200) throw new Error('Cannot claim key: ' + poll.status);
  const { token } = await poll.json();
  const check = await fetch(base + 'device/verify', {
    method: 'POST',
    headers: { Authorization: 'Bearer ' + token },
  });
  if (check.status !== 204) throw new Error('Verification failed: ' + check.status);
  if (duration) {
    const stream = randomUUID();
    const started = Math.floor(Date.now() / 1000) * 1000;
    console.log('Синтетический поток', stream);
    for (let i = 0; i < duration; i++) {
      await wait(1000);
      const packet = syntheticBatch(stream, i, started + i * 1000, 1, i === duration - 1);
      for (let retry = 0; ; retry++) {
        try {
          const response = await fetch(base + 'streams/' + stream + '/batches/' + i, {
            method: 'POST',
            headers: { Authorization: 'Bearer ' + token, 'Content-Type': mediaType },
            body: packet,
            signal: AbortSignal.timeout(10000),
          });
          if (response.status === 401) throw new Error('Device revoked');
          const ack = await response.json();
          if (
            response.ok &&
            ack.stream_id === stream &&
            ack.batch_no === String(i) &&
            ack.sha256 === digest(packet).toString('hex')
          )
            break;
          throw new Error('Unexpected ACK: ' + response.status);
        } catch (e) {
          if (retry >= 4 || (e as Error).message === 'Device revoked') throw e;
          await wait(1000 * 2 ** retry);
        }
      }
    }
    console.log('Все пакеты подтверждены.');
  }
  console.log('Ключ проверен. Тестовый клиент не сохраняет ключ. Отзовите доступ в браузере.');
  process.exit(0);
}
throw new Error('Code expired');
