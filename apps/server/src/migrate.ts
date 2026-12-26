import { createHash } from 'node:crypto';
import { readdir, readFile } from 'node:fs/promises';
import { Client } from 'pg';
import { decoderVersion } from './telemetry/sessions.ts';

// Used only by the short-lived migration container on a dedicated database.
const password = process.env.RELAY_APP_PASSWORD;
if (!password || !/^[a-f0-9]{64}$/.test(password)) throw new Error('Invalid RELAY_APP_PASSWORD');
const db = new Client();
await db.connect();
try {
  await db.query('BEGIN');
  await db.query('SELECT pg_advisory_xact_lock(72540, 1)');
  await db.query(`
    DO $$
    BEGIN
      IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname='relay_migrator') THEN
        CREATE ROLE relay_migrator NOLOGIN;
      END IF;
      IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname='relay_app') THEN
        CREATE ROLE relay_app LOGIN;
      END IF;
      EXECUTE format('GRANT CREATE ON DATABASE %I TO relay_migrator', current_database());
    END $$;
    GRANT CREATE ON SCHEMA public TO relay_migrator;
    ALTER ROLE relay_app PASSWORD '${password}';
    SET LOCAL ROLE relay_migrator;
    CREATE TABLE IF NOT EXISTS public.relay_migrations (
      name text PRIMARY KEY, checksum text NOT NULL, applied_at timestamptz NOT NULL DEFAULT now()
    );
  `);
  const directory = new URL('../migrations/', import.meta.url);
  const files = (await readdir(directory)).filter((f) => /^\d+_\w+\.sql$/.test(f)).sort();
  const { rows } = await db.query('SELECT name, checksum FROM relay_migrations ORDER BY name');
  if (rows.some((row, i) => row.name !== files[i])) throw new Error('Unexpected migration history');
  for (const [i, file] of files.entries()) {
    const source = await readFile(new URL(file, directory), 'utf8');
    const checksum = createHash('sha256').update(source).digest('hex');
    if (rows[i]) {
      if (rows[i].checksum !== checksum) throw new Error('Changed migration: ' + file);
      continue;
    }
    await db.query(source);
    await db.query('INSERT INTO relay_migrations(name, checksum) VALUES ($1,$2)', [file, checksum]);
    console.log('Applied', file);
  }
  // A decoder release can add computed metrics even when there is no DDL. Schedule
  // older streams under the same per-owner RLS policies as HTTP requests. Never
  // reset a running job or retry a permanent failure on every Compose restart.
  const owners = await db.query('SELECT id FROM public.auth_user');
  for (const { id } of owners.rows) {
    await db.query("SELECT set_config('relay.owner_id',$1,true)", [id]);
    await db.query(
      `
      WITH outdated AS (
        UPDATE relay.stream SET rebuild_state='queued',rebuild_position=0,rebuild_version=$1
        WHERE owner_id=$2 AND next_no>0 AND decoder_version<$1
          AND rebuild_state NOT IN ('queued','running')
          AND (rebuild_version IS NULL OR rebuild_version<$1)
        RETURNING owner_id,device_id,stream_id
      )
      INSERT INTO relay.rebuild_queue(owner_id,device_id,stream_id) SELECT * FROM outdated
    `,
      [decoderVersion, id],
    );
  }
  await db.query(`
    GRANT USAGE ON SCHEMA relay TO relay_app;
    GRANT SELECT, INSERT, UPDATE, DELETE ON auth_session, auth_verification TO relay_app;
    GRANT SELECT, INSERT, UPDATE ON auth_user, auth_account TO relay_app;
    GRANT SELECT, INSERT ON relay.account, relay.installation TO relay_app;
    GRANT SELECT, INSERT, UPDATE, DELETE ON relay.pairing TO relay_app;
    GRANT SELECT, INSERT, UPDATE(name, token_hash, paired_at, revoked_at) ON relay.device TO relay_app;
    GRANT UPDATE(raw_bytes) ON relay.account TO relay_app;
    GRANT SELECT, INSERT, UPDATE(next_no, closed, received_at, raw_bytes, samples, projected, errors,
      generation, decoder_version, rebuild_state, rebuild_position, rebuild_version, rebuilt_at)
      ON relay.stream TO relay_app;
    GRANT SELECT, INSERT, UPDATE(status) ON relay.batch TO relay_app;
    GRANT SELECT, INSERT, DELETE ON relay.performance TO relay_app;
    GRANT SELECT, INSERT, UPDATE, DELETE ON relay.game_session TO relay_app;
    GRANT SELECT, INSERT, UPDATE(queued_at), DELETE ON relay.rebuild_queue TO relay_app;
    GRANT SELECT, INSERT, DELETE, UPDATE(job_id) ON relay.projection_job TO relay_app;
    GRANT EXECUTE ON FUNCTION relay.demo_report(bytea, uuid, uuid) TO relay_app;
    COMMIT;
  `);
} finally {
  await db.end();
}
