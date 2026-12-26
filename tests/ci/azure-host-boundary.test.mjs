import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const site = 'https://retailflow-fixture.azurestaticapps.net';
const origin = 'https://rf-demo-api.demo.eastus2.azurecontainerapps.io';
const checker = fileURLToPath(
  new URL('../../frontend/scripts/check-azure-host.mjs', import.meta.url),
);

function probeScenario(directHealth, directAccount, correlationHeader = false, linkedReady = 404) {
  const mockFetch = `
    globalThis.fetch = (input, options) => {
      const url = new URL(input);
      if (options.redirect !== 'manual') throw new Error('Unexpected redirect policy');
      if (url.protocol === 'http:' && url.hostname === new URL(${JSON.stringify(site)}).hostname) {
        const response = new Response(null, { status: 301, headers: { location: ${JSON.stringify(site)} } });
        Object.defineProperty(response, 'url', { value: url.href });
        return response;
      }
      if (url.origin === ${JSON.stringify(site)} && url.pathname === '/api/v1/users/me') {
        if (options.method === 'OPTIONS') return new Response(null, { status: 403 });
        return new Response('{"code":"authentication-required"}', {
          status: 401,
          headers: { 'www-authenticate': 'Bearer', 'content-type': 'application/problem+json', 'x-correlation-id': 'fixture' },
        });
      }
      if (url.origin === ${JSON.stringify(site)} && url.pathname.startsWith('/api/v1/health/')) {
        return new Response(null, { status: url.pathname.endsWith('/ready') ? ${linkedReady} : 404 });
      }
      if (url.origin === ${JSON.stringify(origin)} && ['/health/live', '/health/ready', '/api/v1/users/me'].includes(url.pathname)) {
        const status = url.pathname.startsWith('/health/') ? ${directHealth} : ${directAccount};
        return new Response(null, { status, headers: ${JSON.stringify(correlationHeader ? { 'x-correlation-id': 'fixture' } : {})} });
      }
      throw new Error('Unexpected hosted preflight request');
    };
  `;
  const preload = `data:text/javascript,${encodeURIComponent(mockFetch)}`;
  return spawnSync(process.execPath, ['--import', preload, checker, site, 'preflight', origin], {
    encoding: 'utf8',
    timeout: 10_000,
  });
}

test('Accepts a linked API when the gateway denies direct requests', () => {
  const result = probeScenario(404, 401);
  assert.equal(result.status, 0, result.error?.message ?? result.stderr);
  assert.match(result.stdout, /direct-origin denial/);
});

test('Refuses a public origin that serves health checks', () => {
  const result = probeScenario(200, 401);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /did not deny \/health\/live/);
});

test('Refuses a linked route that reveals database readiness', () => {
  const result = probeScenario(403, 403, false, 503);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /private probe at \/api\/v1\/health\/ready/);
});

test('Checks a business route even when the direct health route is denied', () => {
  const result = probeScenario(403, 200);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /did not deny \/api\/v1\/users\/me/);
});

test('Refuses an application denial presented as a gateway denial', () => {
  const result = probeScenario(401, 401, true);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /before it reached RetailFlow/);
});
