import { checkPipeline } from './telemetry.ts';
import assert from 'node:assert/strict';
import test from 'node:test';
import { randomBytes, randomUUID } from 'node:crypto';
import { execFileSync } from 'node:child_process';
import { Client, Pool } from 'pg';
import { buildApi, reportReader } from '../src/api.ts';
import { registerIdentity } from '../src/auth.ts';

const key = () => randomBytes(32).toString('hex');
const origin = 'https://relay.example.com';

test(
  'first administrator, Better Auth cookie and device lifecycle',
  {
    skip: process.env.RELAY_TEST_IDENTITY !== 'true',
  },
  async (t) => {
    // A dedicated throwaway cluster only. The migrator creates cluster roles.
    const root = new Client();
    await root.connect();
    if (
      (await root.query("SELECT 1 FROM pg_roles WHERE rolname IN ('relay_app', 'relay_migrator')")).rowCount
    ) {
      await root.end();
      throw new Error('Use a disposable cluster without existing Relay roles');
    }
    const database = 'test_' + randomBytes(6).toString('hex');
    await root.query('CREATE DATABASE ' + database);
    const appPassword = key();
    const pool = new Pool({ database, user: 'relay_app', password: appPassword });
    const admin = new Client({ database });
    await admin.connect();
    const setupKey = key();
    const api = buildApi({}, reportReader(pool));
    t.after(async () => {
      await api.close();
      await pool.end();
      await admin.end();
      await root.query('DROP DATABASE ' + database);
      await root.query('DROP ROLE IF EXISTS relay_app, relay_migrator');
      await root.end();
    });
    const migrate = () => {
      execFileSync(process.execPath, ['src/migrate.ts'], {
        env: { ...process.env, PGDATABASE: database, RELAY_APP_PASSWORD: appPassword },
      });
    };
    migrate();
    migrate();
    registerIdentity(api, pool, { origin, secret: key(), setupKey });
    const email = 'owner@example.com',
      password = key();
    const setup = { name: 'Owner', email, password, setupKey };
    const post = (path: string, payload: object = {}, cookie = '') =>
      api.inject({ method: 'POST', url: '/v1/' + path, headers: { origin, cookie }, payload });
    const get = (path: string, cookie = '') => api.inject({ url: '/v1/' + path, headers: { cookie } });
    const machine = (path: string, token: string) =>
      api.inject({ method: 'POST', url: '/v1/' + path, headers: { authorization: 'Bearer ' + token } });

    assert.equal((await get('session')).json().setupRequired, true);
    assert.equal((await post('setup', { ...setup, setupKey: key() })).statusCode, 403);
    assert.equal((await api.inject({ method: 'POST', url: '/v1/setup', payload: setup })).statusCode, 403);
    assert.equal(
      (await api.inject({ method: 'POST', url: '/api/auth/sign-up/email', payload: setup })).statusCode,
      404,
    );
    const results = await Promise.all([post('setup', setup), post('setup', setup)]);
    assert.deepEqual(
      results.map((r) => r.statusCode).sort(),
      [201, 409],
      results.map((r) => r.body).join(','),
    );
    assert.equal((await get('session')).json().setupRequired, false);
    assert.equal((await post('setup', { ...setup, email: 'other@example.com' })).statusCode, 409);
    assert.equal((await admin.query('SELECT count(*)::int AS n FROM auth_user')).rows[0].n, 1);
    assert.equal((await post('login', { email, password: key() })).statusCode, 401);
    assert.equal(
      (await api.inject({ method: 'POST', url: '/v1/login', payload: { email, password } })).statusCode,
      403,
    );
    const login = await post('login', { email, password });
    assert.equal(login.statusCode, 204, login.body);
    const cookie = login.cookies.map((c) => c.name + '=' + c.value).join('; ');
    assert.ok(login.cookies.some((c) => c.httpOnly && c.secure && c.sameSite));
    assert.equal((await get('session', cookie)).json().user.role, 'admin');
    assert.equal((await get('devices')).statusCode, 401);

    const { code, pollToken } = (await post('pairings', { name: 'Cockpit' })).json();
    assert.equal((await machine('pairings/poll', pollToken)).statusCode, 202);
    assert.equal((await post('pairings/preview', { code })).statusCode, 401);
    const preview = (await post('pairings/preview', { code }, cookie)).json();
    assert.equal(preview.name, 'Cockpit');
    const approve = () => post('pairings/approve', { code, id: preview.id }, cookie);
    const assigned = await approve();
    assert.equal(assigned.statusCode, 201, assigned.body);
    assert.equal((await approve()).statusCode, 404);
    const polls = await Promise.all([
      machine('pairings/poll', pollToken),
      machine('pairings/poll', pollToken),
    ]);
    assert.deepEqual(polls.map((r) => r.statusCode).sort(), [200, 410]);
    const { token, id } = polls.find((r) => r.statusCode === 200)!.json();
    assert.equal((await machine('device/verify', token)).statusCode, 204);
    assert.equal(
      (await api.inject({ url: '/v1/devices', headers: { authorization: 'Bearer ' + token } })).statusCode,
      401,
    );
    await checkPipeline(api, pool, admin, cookie, token, migrate);
    const list = await get('devices', cookie);
    assert.equal(list.json().devices[0].status, 'active');
    assert.ok(!list.body.includes(token));
    const url = '/v1/devices/' + id;
    assert.equal(
      (await api.inject({ method: 'DELETE', url, headers: { origin: 'https://foreign.example', cookie } }))
        .statusCode,
      403,
    );
    assert.equal(
      (await api.inject({ method: 'PATCH', url, headers: { origin, cookie }, payload: { name: 'Desk' } }))
        .statusCode,
      204,
    );
    assert.equal((await get('devices', cookie)).json().devices[0].name, 'Desk');
    const other = randomUUID(),
      foreignId = randomUUID();
    await admin.query('INSERT INTO relay.account(owner_id,auth_subject) VALUES ($1,$2)', [other, other]);
    await admin.query('INSERT INTO relay.device(owner_id,device_id,token_hash) VALUES ($1,$2,$3)', [
      other,
      foreignId,
      randomBytes(32),
    ]);
    assert.equal((await get('devices', cookie)).json().devices.length, 1);
    assert.equal(
      (await api.inject({ method: 'DELETE', url: '/v1/devices/' + foreignId, headers: { origin, cookie } }))
        .statusCode,
      404,
    );
    assert.equal((await api.inject({ method: 'DELETE', url, headers: { origin, cookie } })).statusCode, 204);
    assert.equal((await machine('device/verify', token)).statusCode, 401);
    assert.equal((await machine('streams/' + randomUUID() + '/batches/0', token)).statusCode, 401);
    assert.equal((await get('devices', cookie)).json().devices[0].status, 'revoked');
    const cancelled = (await post('pairings', { name: 'Cancelled' })).json();
    const pending = (await post('pairings/preview', { code: cancelled.code }, cookie)).json();
    const approved = (
      await post('pairings/approve', { code: cancelled.code, id: pending.id }, cookie)
    ).json();
    assert.equal(
      (await api.inject({ method: 'DELETE', url: '/v1/devices/' + approved.id, headers: { origin, cookie } }))
        .statusCode,
      204,
    );
    assert.equal((await machine('pairings/poll', cancelled.pollToken)).statusCode, 410);
    const second = (await post('pairings', { name: 'expired' })).json();
    await admin.query('UPDATE relay.pairing SET expires_at=now()');
    assert.equal((await post('pairings/preview', { code: second.code }, cookie)).statusCode, 404);
    assert.equal((await machine('pairings/poll', second.pollToken)).statusCode, 410);
    assert.equal((await post('logout', {}, cookie)).statusCode, 204);
    assert.equal((await get('devices', cookie)).statusCode, 401);
    for (let i = 0; i < 5; i++) await post('setup', { ...setup, setupKey: key() });
    assert.equal((await post('setup', setup)).statusCode, 429);
  },
);
