// Exercise pairing inside the API container, without connecting to a game.
import { setTimeout as wait } from 'node:timers/promises';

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
  console.log('Ключ проверен. Тестовый клиент не сохраняет ключ. Отзовите доступ в браузере.');
  process.exit(0);
}
throw new Error('Code expired');
