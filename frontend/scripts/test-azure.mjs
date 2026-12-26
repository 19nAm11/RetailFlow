import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtemp, readFile, readdir, rm, rmdir } from 'node:fs/promises';
import { join } from 'node:path';

const fixture = {
  VITE_PUBLIC_SITE_URL: 'https://retailflow.example.invalid',
  VITE_API_BASE_URL: '/api/v1',
  VITE_OIDC_PROVIDER: 'auth0',
  VITE_OIDC_ISSUER: 'https://identity.retailflow.test/',
  VITE_OIDC_CLIENT_ID: 'retailflow-browser-test',
  VITE_OIDC_AUDIENCE: 'retailflow-api-test',
  SWA_CLI_DEPLOYMENT_TOKEN: 'retailflow-hosting-deploy-test-canary',
  AUTH0_CLIENT_SECRET: 'retailflow-hosting-client-test-canary',
};
const env = Object.fromEntries(
  Object.entries(process.env).filter(([key]) => !key.startsWith('VITE_')),
);
const buildArgs = ['scripts/package-azure.mjs', '--test-output'];
const rejected = spawnSync(process.execPath, buildArgs, {
  env: { ...env, ...fixture, VITE_OIDC_CLIENT_SECRET: 'test-only-canary' },
  encoding: 'utf8',
});
assert.equal(rejected.status, 1, 'The browser build accepted a secret key.');
assert.match(rejected.stderr, /Unexpected VITE_ setting/);
const built = spawnSync(process.execPath, buildArgs, {
  stdio: 'inherit',
  env: { ...env, ...fixture },
});
assert.equal(built.status, 0, 'The Azure fixture build failed.');

for (const entry of await readdir('test-results/azure-site', {
  recursive: true,
  withFileTypes: true,
})) {
  if (!entry.isFile()) continue;
  const contents = await readFile(join(entry.parentPath, entry.name), 'utf8');
  assert.ok(!contents.includes(fixture.AUTH0_CLIENT_SECRET));
  assert.ok(!contents.includes(fixture.SWA_CLI_DEPLOYMENT_TOKEN));
}
delete env.SWA_CLI_DEPLOYMENT_TOKEN;
delete env.AUTH0_CLIENT_SECRET;
const tls = await mkdtemp('test-results/azure-tls-');
const certificate = `${tls}/localhost.crt`;
const key = `${tls}/localhost.key`;
try {
  const openssl = spawnSync(
    env.OPENSSL_BIN || 'openssl',
    [
      'req',
      '-x509',
      '-newkey',
      'rsa:2048',
      '-sha256',
      '-nodes',
      '-days',
      '1',
      '-subj',
      '/CN=localhost',
      '-addext',
      'subjectAltName=DNS:localhost',
      '-keyout',
      key,
      '-out',
      certificate,
    ],
    { env, encoding: 'utf8' },
  );
  assert.equal(
    openssl.status,
    0,
    'OpenSSL could not create the localhost test certificate.',
  );
  const browser = spawnSync(
    process.execPath,
    [
      'node_modules/@playwright/test/cli.js',
      'test',
      '-c',
      'playwright.azure.config.ts',
      ...process.argv.slice(2),
    ],
    {
      stdio: 'inherit',
      env: {
        ...env,
        RETAILFLOW_AUTH_TEST_ORIGIN: 'https://localhost:4175',
        RETAILFLOW_SWA_CERT: certificate,
        RETAILFLOW_SWA_KEY: key,
      },
    },
  );
  process.exitCode = browser.status ?? 1;
} finally {
  await rm(certificate, { force: true });
  await rm(key, { force: true });
  await rmdir(tls);
}
