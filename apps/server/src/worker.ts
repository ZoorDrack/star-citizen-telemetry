import { Kysely, PostgresDialect } from 'kysely';
import { Pool } from 'pg';
import { setTimeout as wait } from 'node:timers/promises';
import { processOne } from './telemetry/project.ts';

const pool = new Pool({ max: 2, connectionTimeoutMillis: 4000, statement_timeout: 15000 });
pool.on('error', () => console.error('Worker connection failed'));
const db = new Kysely<unknown>({ dialect: new PostgresDialect({ pool }) });
let running = true;
for (const sig of ['SIGINT', 'SIGTERM'])
  process.once(sig, () => {
    running = false;
  });
while (running) {
  try {
    if (!(await processOne(db))) await wait(250);
  } catch (error) {
    console.error('Projection failed, retrying', (error as { code?: string }).code);
    await wait(2000);
  }
}
await db.destroy();
