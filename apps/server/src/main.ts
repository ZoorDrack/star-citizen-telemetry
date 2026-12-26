import { Pool } from 'pg';
import { buildApi, reportReader } from './api.ts';

const db = new Pool({ max: 5, connectionTimeoutMillis: 3000, statement_timeout: 5000 });
db.on('error', () => console.error('Idle database connection failed'));
const api = buildApi(process.env, reportReader(db));
api.addHook('onClose', async () => db.end());
for (const signal of ['SIGTERM', 'SIGINT']) {
  process.once(signal, () => void api.close());
}

await api.listen({ host: '127.0.0.1', port: 3000 });
