import assert from 'node:assert/strict';
import test from 'node:test';
import { randomUUID } from 'node:crypto';
import { buildApi } from '../src/api.ts';

const flags = {
  FEATURE_ORGANIZATIONS: 'true', FEATURE_DATA_SHARING: 'true', FEATURE_GROUP_ANALYTICS: 'true',
};
const url = `/v1/demo/organizations/${randomUUID()}/operations/${randomUUID()}/summary`;
const headers = { authorization: 'Bearer ' + 'a'.repeat(64) };

test('closed by default and when any cap is absent or malformed', async () => {
  for (const env of [{}, ...Object.keys(flags).map(key => ({ ...flags, [key]: '1' }))]) {
    let calls = 0;
    const api = buildApi(env, async () => { calls++; return undefined; });
    assert.equal((await api.inject('/health')).statusCode, 200);
    assert.equal((await api.inject({ url, headers })).statusCode, 404);
    assert.equal(calls, 0);
    await api.close();
  }
});

test('malformed credentials, unknown sessions and errors never produce a report', async t => {
  let calls = 0;
  const api = buildApi(flags, async hash => {
    assert.equal(hash.length, 32);
    if (calls++) throw new Error('private database details');
    return undefined;
  });
  t.after(() => api.close());
  assert.equal((await api.inject(url)).statusCode, 401);
  assert.equal((await api.inject({ url: url.replace(/organizations\/[^/]+/, 'organizations/x'), headers })).statusCode, 400);
  assert.equal(calls, 0);
  assert.equal((await api.inject({ url, headers })).statusCode, 404);
  const response = await api.inject({ url, headers });
  assert.equal(response.statusCode, 503);
  assert.deepEqual(response.json(), { code: 'unavailable' });
});
