import assert from 'node:assert/strict';
import { preview } from 'vite';

const server = await preview({ preview: { host: '127.0.0.1', port: 0 } });
try {
  const base = server.resolvedUrls.local[0];
  for (const [path, status, indexed] of [
    ['/', 200, true],
    ['/features', 200, true],
    ['/architecture/', 200, true],
    ['/demo', 200, true],
    ['/demo/stores', 200, true],
    ['/demo/products', 200, true],
    ['/demo/inventory/', 200, true],
    ['/demo/orders', 200, true],
    ['/demo/analytics', 200, true],
    ['/demo/orders/new', 404, false],
    ['/demo/ORDERS', 404, false],
    ['/register', 200, true],
    ['/app/orders', 200, false],
    ['/login', 200, false],
    ['/auth/callback', 200, false],
    ['/signed-out', 200, false],
    ['/FEATURES', 404, false],
    ['/404', 404, false],
    ['/private', 404, false],
    ['/app/unknown', 404, false],
    ['/sample', 404, false],
  ]) {
    const response = await fetch(new URL(path + '?marker=discard-me', base), {
      headers: { Accept: 'text/html', Origin: 'http://localhost:4999' },
    });
    assert.equal(response.status, status, path);
    assert.equal(response.headers.get('x-frame-options'), 'DENY', path);
    assert.equal(
      response.headers.get('x-content-type-options'),
      'nosniff',
      path,
    );
    assert.equal(response.headers.get('referrer-policy'), 'no-referrer', path);
    assert.equal(response.headers.get('cache-control'), 'no-store', path);
    assert.match(
      response.headers.get('permissions-policy'),
      /camera=\(\)/,
      path,
    );
    const policy = response.headers.get('content-security-policy');
    assert.match(policy, /frame-ancestors 'none'/, path);
    assert.match(policy, /script-src 'self'/, path);
    assert.equal(
      response.headers.get('access-control-allow-origin'),
      null,
      path,
    );
    const html = await response.text();
    assert.match(
      html,
      /<meta http-equiv="Content-Security-Policy" content="default-src 'self';[^"]*connect-src 'self'/,
      path,
    );
    assert.ok(html.indexOf('connect-src') < html.indexOf('<script'), path);
    assert.ok(
      html.includes(
        'name="robots" content="' +
          (indexed ? 'index, follow' : 'noindex, nofollow') +
          '"',
      ),
      path,
    );
    assert.ok(!html.includes('discard-me'), path);
    assert.match(html, /property="og:title"/, path);
    if (status === 404)
      assert.match(html, /<title>Page not found \| RetailFlow<\/title>/, path);
    console.log(response.status, path);
  }
} finally {
  await server.close();
}
