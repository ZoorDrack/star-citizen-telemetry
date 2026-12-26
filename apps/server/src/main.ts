import { Pool } from 'pg';
import { buildApi, reportReader } from './api.ts';
import { registerIdentity } from './auth.ts';

const db = new Pool({ max: 10, connectionTimeoutMillis: 3000, statement_timeout: 10000 });
db.on('error', () => console.error('Idle database connection failed'));
const api = buildApi(process.env, reportReader(db));
registerIdentity(api, db, {
  origin: process.env.RELAY_ORIGIN ?? '',
  secret: process.env.BETTER_AUTH_SECRET ?? '',
  setupKey: process.env.RELAY_SETUP_KEY ?? '',
});
api.addHook('onClose', async () => db.end());
for (const signal of ['SIGTERM', 'SIGINT']) {
  process.once(signal, () => void api.close());
}
await api.listen({ host: process.env.RELAY_LISTEN ?? '127.0.0.1', port: 3000 });
