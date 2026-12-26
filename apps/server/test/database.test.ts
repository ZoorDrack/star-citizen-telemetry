import assert from 'node:assert/strict';
import { randomBytes, randomUUID } from 'node:crypto';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import { Client } from 'pg';
import { buildApi, reportReader } from '../src/api.ts';

// Run only in an empty scratch database. DDL and fixtures roll back together.
test('synthetic report respects live SQL permissions on every request', {
  skip: process.env.RELAY_TEST_DATABASE !== 'true',
}, async t => {
  const db = new Client();
  await db.connect();
  t.after(async () => { await db.query('ROLLBACK'); await db.end(); });
  await db.query('BEGIN');
  for (const name of ['001_capture', '002_platform', '003_auth', '004_telemetry', '005_history']) {
    await db.query(await readFile(new URL('../migrations/' + name + '.sql', import.meta.url), 'utf8'));
  }
  await db.query(`
    CREATE ROLE relay_report_test NOLOGIN NOSUPERUSER NOBYPASSRLS;
    GRANT USAGE ON SCHEMA relay TO relay_report_test;
    GRANT EXECUTE ON FUNCTION relay.demo_report(bytea, uuid, uuid) TO relay_report_test;
  `);
  const org = randomUUID(), team = randomUUID(), op = randomUUID();
  const token = randomBytes(32).toString('hex');
  const [viewer, a, b] = [randomUUID(), randomUUID(), randomUUID()];
  await db.query("INSERT INTO relay.organization VALUES ($1,'fixture')", [org]);
  await db.query("INSERT INTO relay.team VALUES ($1,$2,'group')", [org, team]);
  await db.query(`INSERT INTO relay.operation VALUES ($1,$2,$3,now()-interval '1 hour',now())`, [org, team, op]);
  for (const id of [viewer, a, b]) {
    await db.query("SELECT set_config('relay.owner_id',$1,true)", [id]);
    await db.query('INSERT INTO relay.account VALUES ($1,$2)', [id, id]);
    await db.query('INSERT INTO relay.membership VALUES ($1,$2,$3)', [org, id, id === viewer ? 'analyst' : 'member']);
    await db.query('INSERT INTO relay.team_member VALUES ($1,$2,$3)', [org, team, id]);
  }
  await db.query(`INSERT INTO relay.demo_session VALUES (sha256(convert_to($1,'UTF8')),$2,now()+interval '1 hour')`, [token, viewer]);
  for (const [id, fps] of [[a, 40], [b, 80]]) {
    await db.query(`INSERT INTO relay.demo_sample VALUES
      ($1,$2,$3,$4,now()-interval '1 minute',$5),($1,$2,$3,$4,now(),999)`, [org, team, op, id, fps]);
    await db.query(`INSERT INTO relay.sharing_permission VALUES
      ($1,$2,$3,$4,$5,now()-interval '1 hour',now()+interval '1 hour')`,
    [org, team, op, id, id === a ? 'performance' : 'hardware']);
  }
  const api = buildApi({
    FEATURE_ORGANIZATIONS: 'true', FEATURE_DATA_SHARING: 'true', FEATURE_GROUP_ANALYTICS: 'true',
  }, reportReader(db));
  t.after(() => api.close());
  async function request(id = org, secret = token) {
    await db.query('SET LOCAL ROLE relay_report_test');
    try {
      return await api.inject({
        url: `/v1/demo/organizations/${id}/operations/${op}/summary`,
        headers: { authorization: 'Bearer ' + secret },
      });
    } finally {
      await db.query('RESET ROLE');
    }
  }
  assert.equal((await request()).statusCode, 404);
  await db.query('UPDATE relay.platform_settings SET organizations=true, data_sharing=true, group_analytics=true');
  assert.equal((await request(randomUUID())).statusCode, 404);
  assert.equal((await request(org, '0'.repeat(64))).statusCode, 404);
  // One consent for performance, one for hardware. No group yet.
  assert.equal((await request()).statusCode, 404);
  await db.query("UPDATE relay.sharing_permission SET category='performance' WHERE owner_id=$1", [b]);
  assert.deepEqual((await request()).json(), { source: 'synthetic', participants: 2, samples: 2, average_fps: 60 });
  for (const flag of ['organizations', 'group_analytics', 'data_sharing']) {
    await db.query(`UPDATE relay.platform_settings SET ${flag}=false`);
    assert.equal((await request()).statusCode, 404);
    await db.query(`UPDATE relay.platform_settings SET ${flag}=true`);
  }
  await db.query('UPDATE relay.demo_session SET revoked_at=now()');
  assert.equal((await request()).statusCode, 404);
  await db.query('UPDATE relay.demo_session SET revoked_at=NULL');
  await db.query("UPDATE relay.membership SET role='member' WHERE owner_id=$1", [viewer]);
  assert.equal((await request()).statusCode, 404);
  await db.query("UPDATE relay.membership SET role='owner' WHERE owner_id=$1", [viewer]);
  await db.query('UPDATE relay.sharing_permission SET revoked_at=now() WHERE owner_id=$1', [a]);
  assert.equal((await request()).statusCode, 404);
  await db.query('UPDATE relay.sharing_permission SET revoked_at=NULL');
  assert.equal((await request()).json().average_fps, 60);
  await db.query("UPDATE relay.sharing_permission SET valid_until=now() WHERE owner_id=$1", [b]);
  assert.equal((await request()).statusCode, 404);
  await db.query("UPDATE relay.sharing_permission SET valid_until=now()+interval '1 hour' WHERE owner_id=$1", [b]);
  assert.equal((await request()).statusCode, 200);
  await db.query('DELETE FROM relay.team_member WHERE owner_id=$1', [viewer]);
  assert.equal((await request()).statusCode, 404);
  await db.query('INSERT INTO relay.team_member VALUES ($1,$2,$3)', [org, team, viewer]);
  assert.equal((await request()).statusCode, 200);
  await db.query('DELETE FROM relay.membership WHERE owner_id=$1', [b]);
  assert.equal((await request()).statusCode, 404);
  assert.equal((await db.query('SELECT count(*)::int AS n FROM relay.sharing_permission')).rows[0].n, 1);
  for (const table of ['batch', 'performance', 'demo_sample', 'sharing_permission']) {
    const result = await db.query("SELECT has_table_privilege('relay_report_test',$1,'SELECT') AS allowed", ['relay.' + table]);
    assert.equal(result.rows[0].allowed, false);
  }
});
