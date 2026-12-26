// Compare the standalone DSM file with the build configuration without starting Docker.
import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { copyFileSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const cwd = mkdtempSync(join(tmpdir(), 'relay-dsm-'));
const standalone = spawnSync('docker-compose', ['version']).status === 0;
const [exe, ...args] = standalone ? ['docker-compose'] : ['docker', 'compose'];

function config(file, prefix) {
  const env = { PATH: process.env.PATH, HOME: process.env.HOME, RELAY_IMAGE_PREFIX: prefix };
  const flags = ['--env-file', join(cwd, '.env'), '-p', 'verse-relay', '-f', file, 'config', '--format', 'json'];
  const model = JSON.parse(execFileSync(exe, [...args, ...flags], { cwd, env, encoding: 'utf8' }));
  // Compare expanded services, not the YAML anchor used to define them.
  delete model['x-server'];
  return model;
}

try {
  copyFileSync(join(root, 'infrastructure/synology/docker-compose.yml'), join(cwd, 'docker-compose.yml'));
  writeFileSync(join(cwd, '.env'), [
    'POSTGRES_PASSWORD=test', 'RELAY_APP_PASSWORD=test', 'BETTER_AUTH_SECRET=test', 'RELAY_SETUP_KEY=test',
    'RELAY_TLS_MODE=proxy', 'RELAY_HOST=relay.example.test', 'RELAY_ORIGIN=https://relay.example.test',
    'RELAY_PORT=18080', 'RELAY_BIND=127.0.0.1',
  ].join('\n'));
  for (const prefix of [undefined, 'custom']) {
    const expected = config(join(root, 'compose.yaml'), prefix);
    const actual = config('docker-compose.yml', prefix);
    assert.equal(expected.volumes.postgres.name, 'verse-relay_postgres');
    assert.equal(expected.services.api.build.target, 'server');
    assert.equal(expected.services.web.build.target, 'web');
    for (const name of ['api', 'migrate', 'worker', 'web']) {
      const service = expected.services[name];
      delete service.build;
      service.image = (prefix ?? 'relay') + (name === 'web' ? '-web:latest' : '-api:local');
      service.pull_policy = 'never';
    }
    assert.deepEqual(actual, expected);
  }
  console.log('Synology Compose OK');
} finally {
  rmSync(cwd, { recursive: true, force: true });
}
