import { createHash } from 'node:crypto';
import { Kysely, sql } from 'kysely';

export type Database = Kysely<unknown>;
export const digest = (value: string | Buffer) => createHash('sha256').update(value).digest();
export const limit = (max: number) => ({ rateLimit: { max, timeWindow: '1 minute' } });

export async function asOwner<T>(
  db: Database,
  id: string,
  work: (tx: Database) => Promise<T>,
  consistent = false,
) {
  const transaction = db.transaction();
  return (consistent ? transaction.setIsolationLevel('repeatable read') : transaction).execute(async (tx) => {
    await sql`SELECT set_config('relay.owner_id', ${id}, true)`.execute(tx);
    return work(tx);
  });
}
