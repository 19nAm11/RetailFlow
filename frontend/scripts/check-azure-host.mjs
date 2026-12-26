import assert from 'node:assert/strict';

const [value, phase, apiOrigin] = process.argv.slice(2);
assert.ok(phase === 'preflight' || phase === 'verify');
const site = new URL(value);
assert.equal(site.protocol, 'https:');
assert.equal(value, site.origin);
const api = new URL(apiOrigin);
assert.equal(api.protocol, 'https:');
assert.equal(apiOrigin, api.origin);
assert.match(
  api.hostname,
  /^rf-demo-api\.[a-z0-9.-]+\.azurecontainerapps\.io$/,
);

async function request(url, options = {}) {
  return fetch(new URL(url, site), {
    ...options,
    redirect: 'manual',
    signal: AbortSignal.timeout(15_000),
  });
}

const plain = await request(`http://${site.hostname}/`);
assert.ok(
  [301, 302, 307, 308].includes(plain.status),
  'HTTP did not redirect.',
);
const location = plain.headers.get('location');
assert.ok(location, 'The HTTPS redirect has no destination.');
assert.equal(new URL(location, plain.url).origin, site.origin);

const account = await request('/api/v1/users/me');
assert.equal(
  account.status,
  401,
  'The same-origin API must reject anonymous requests.',
);
assert.match(account.headers.get('www-authenticate') ?? '', /^Bearer\b/i);
assert.match(
  account.headers.get('content-type') ?? '',
  /^application\/problem\+json\b/i,
);
assert.ok(
  account.headers.get('x-correlation-id'),
  'The proxy dropped the API correlation header.',
);
assert.equal((await account.json()).code, 'authentication-required');

for (const path of ['/api/v1/health/live', '/api/v1/health/ready']) {
  const probe = await request(path);
  assert.equal(
    probe.status,
    404,
    `Linked API exposed a private probe at ${path}.`,
  );
}

for (const path of ['/health/live', '/health/ready', '/api/v1/users/me']) {
  const direct = await request(new URL(path, api));
  assert.ok(
    [401, 403, 404].includes(direct.status) &&
      !direct.headers.has('x-correlation-id'),
    `Direct Container Apps ingress did not deny ${path} before it reached RetailFlow.`,
  );
}

const cors = await request('/api/v1/users/me', {
  method: 'OPTIONS',
  headers: {
    Origin: 'https://unapproved-origin.example.invalid',
    'Access-Control-Request-Method': 'GET',
    'Access-Control-Request-Headers': 'authorization',
  },
});
assert.equal(cors.headers.get('access-control-allow-origin'), null);
assert.equal(cors.headers.get('access-control-allow-credentials'), null);
console.log(
  'HTTPS redirect, same-origin API denial, direct-origin denial and cross-origin policy passed.',
);

if (phase === 'verify') {
  for (const [path, privatePage] of [
    ['/', false],
    ['/demo/inventory', false],
    ['/app/inventory/movements', true],
    ['/app/orders/new', true],
    ['/auth/callback', true],
    ['/signed-out', true],
  ]) {
    const response = await request(path);
    assert.equal(response.status, 200, path);
    assert.match(
      response.headers.get('content-type') ?? '',
      /^text\/html\b/i,
      path,
    );
    assert.match(
      response.headers.get('strict-transport-security') ?? '',
      /\bmax-age=[1-9]\d*/,
      path,
    );
    const html = await response.text();
    assert.ok(
      html.includes(`name="site-origin" content="${site.origin}"`),
      path,
    );
    if (privatePage) {
      assert.equal(response.headers.get('x-robots-tag'), 'noindex', path);
      assert.match(
        response.headers.get('cache-control') ?? '',
        /\bno-store\b/,
        path,
      );
      assert.ok(
        html.includes('name="robots" content="noindex, nofollow"'),
        path,
      );
    }
  }
  for (const path of [
    '/app/unknown',
    '/demo/unknown',
    '/assets/retailflow-missing.js',
  ]) {
    assert.equal((await request(path)).status, 404, path);
  }
  console.log(
    'Published static routes, nested links and missing resources passed.',
  );
}
