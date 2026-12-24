const assert = require('node:assert/strict');
const { randomBytes, randomUUID } = require('node:crypto');
const { readFileSync } = require('node:fs');
const { resolve } = require('node:path');
const { chromium, expect } = require('@playwright/test');

const web = 'https://localhost:5173';
const api = 'http://127.0.0.1:5080';
const issuer = 'https://localhost:8443/realms/retailflow-dev';
const north = '3165fb9e-a50b-48b9-b840-3f278870ba01';
const south = '3165fb9e-a50b-48b9-b840-3f278870ba02';

async function main() {
  const [username, password] = readFileSync(
    resolve(
      process.env.LOCALAPPDATA,
      'RetailFlow/local-auth/manager-login.txt',
    ),
    'utf8',
  )
    .trim()
    .split(/\r?\n/);
  const browser = await chromium.launch();
  let step = 'trusted discovery and public API challenge';
  let page;
  try {
    const context = await browser.newContext();
    const discovery = await context.request.get(
      `${issuer}/.well-known/openid-configuration`,
    );
    assert.equal(discovery.status(), 200);
    const metadata = await discovery.json();
    assert.equal(metadata.issuer, issuer);
    assert.ok(metadata.code_challenge_methods_supported.includes('S256'));
    assert.equal(
      (await context.request.get(`${api}/health/ready`)).status(),
      200,
    );
    assert.equal(
      (await context.request.get(`${api}/api/v1/users/me`)).status(),
      401,
    );
    console.log('Discovery 200, API ready 200, anonymous API 401');

    step = 'Keycloak rejects an unregistered callback';
    const invalidRedirect = new URL(metadata.authorization_endpoint);
    invalidRedirect.search = new URLSearchParams({
      client_id: 'retailflow-web-local',
      redirect_uri: `${web}/unregistered-callback`,
      response_type: 'code',
      scope: 'openid',
      code_challenge_method: 'S256',
      code_challenge: randomBytes(32).toString('base64url'),
    });
    assert.equal(
      (
        await context.request.get(invalidRedirect.href, { maxRedirects: 0 })
      ).status(),
      400,
    );
    console.log('Unregistered callback 400');

    step = 'load the RetailFlow sign-in screen';
    page = await context.newPage();
    const successfulReads = new Set();
    page.on('response', (response) => {
      const url = new URL(response.url());
      if (
        url.origin === web &&
        url.pathname.startsWith('/api/v1/') &&
        response.request().method() === 'GET' &&
        response.ok()
      ) {
        successfulReads.add(url.pathname);
      }
    });
    async function requireReads(paths) {
      await expect
        .poll(() => paths.every((path) => successfulReads.has(path)), {
          timeout: 15_000,
        })
        .toBe(true);
    }
    assert.equal((await page.goto(`${web}/app?store=${north}`)).status(), 200);
    await expect(
      page.getByRole('heading', { name: 'Sign in to RetailFlow' }),
    ).toBeVisible();
    step = 'redirect from RetailFlow to Keycloak with PKCE';
    await page.getByRole('button', { name: 'Continue to sign in' }).click();
    await page.waitForURL(`${issuer}/protocol/openid-connect/auth?*`);
    const signIn = new URL(page.url());
    assert.equal(signIn.searchParams.get('code_challenge_method'), 'S256');
    assert.equal(
      signIn.searchParams.get('redirect_uri'),
      `${web}/auth/callback`,
    );
    assert.ok(signIn.searchParams.get('state'));
    assert.ok(signIn.searchParams.get('nonce'));
    step = 'enter the local manager credentials at Keycloak';
    await page.locator('#username').fill(username);
    await page.locator('#password').fill(password);
    const profileRequest = page.waitForResponse(
      (response) => new URL(response.url()).pathname === '/api/v1/users/me',
    );
    step = 'redeem the Keycloak callback and load the account';
    await page.locator('#kc-login').click();
    const profile = await profileRequest;
    const authorization = await profile.request().headerValue('authorization');
    if (profile.status() !== 200 && authorization?.startsWith('Bearer ')) {
      const [header, payload] = authorization.slice(7).split('.');
      const readSegment = (segment) =>
        JSON.parse(Buffer.from(segment, 'base64url').toString('utf8'));
      const claims = readSegment(payload);
      console.error('Account check', profile.status(), {
        issuerMatches: claims.iss === issuer,
        audienceMatches: [claims.aud].flat().includes('retailflow-api-local'),
        hasSubject: typeof claims.sub === 'string' && claims.sub.length > 0,
        usesRS256: readSegment(header).alg === 'RS256',
        issuedSecondsAgo: Math.floor(Date.now() / 1000) - claims.iat,
        expiresInSeconds: claims.exp - Math.floor(Date.now() / 1000),
      });
    }
    assert.equal(profile.status(), 200);
    step = 'restore the requested dashboard after callback';
    await expect(
      page.getByRole('heading', { name: 'Dashboard overview' }),
    ).toBeVisible();
    assert.equal(page.url(), `${web}/app?store=${north}`);
    assert.ok(authorization?.startsWith('Bearer '));
    assert.equal(
      await page.evaluate(() =>
        [localStorage, sessionStorage].some((storage) =>
          Object.values(storage).some((value) =>
            /"(access_token|id_token|refresh_token)"\s*:/.test(value),
          ),
        ),
      ),
      false,
    );
    console.log('PKCE callback restored the dashboard; live account API 200');
    await requireReads([
      '/api/v1/analytics/sales',
      '/api/v1/analytics/operations',
      '/api/v1/orders',
    ]);
    await expect(
      page.getByRole('heading', { name: 'Confirmed sales' }),
    ).toBeVisible();
    await expect(
      page.getByRole('heading', { name: 'Active reservations' }),
    ).toBeVisible();
    console.log(
      'Dashboard sales, reservations, low stock and recent orders loaded from the API',
    );

    step = 'store authorization';
    const catalog = (store) => `${api}/api/v1/stores/${store}/products`;
    const headers = { authorization };
    assert.equal(
      (await context.request.get(catalog(north), { headers })).status(),
      200,
    );
    assert.equal(
      (await context.request.get(catalog(south), { headers })).status(),
      403,
    );
    console.log('Authorized North catalog 200; unauthorized South catalog 403');
    assert.equal(
      (
        await context.request.get(`${api}/api/v1/products`, { headers })
      ).status(),
      403,
    );
    assert.equal(
      (
        await context.request.get(`${api}/api/v1/stores/${south}/inventory`, {
          headers,
        })
      ).status(),
      403,
    );
    const unauthorizedWindow = new URLSearchParams({
      storeIds: `${north},${south}`,
      from: '2026-01-01T00:00:00Z',
      to: '2026-01-02T00:00:00Z',
    });
    assert.equal(
      (
        await context.request.get(
          `${api}/api/v1/analytics/sales?${unauthorizedWindow}`,
          { headers },
        )
      ).status(),
      403,
    );
    console.log(
      'Admin catalog, unassigned inventory and mixed-scope analytics rejected with 403',
    );
    const absent = randomUUID();
    for (const suffix of ['', '/events']) {
      assert.equal(
        (
          await context.request.get(`${api}/api/v1/orders/${absent}${suffix}`, {
            headers,
          })
        ).status(),
        404,
      );
    }
    console.log('Unknown order and event history rejected with 404');

    const navigation = page.getByRole('navigation', { name: 'Workspace' });
    for (const [label, endpoint] of [
      ['Stores', '/api/v1/stores'],
      ['Products', `/api/v1/stores/${north}/products`],
      ['Inventory', `/api/v1/stores/${north}/inventory`],
      ['Orders', '/api/v1/orders'],
      ['Analytics', '/api/v1/analytics/top-products'],
    ]) {
      step = `${label} page with a live API response`;
      // The shell preloads the store directory and can reuse it on the Stores page.
      const response =
        label === 'Stores'
          ? null
          : page.waitForResponse(
              (result) => new URL(result.url()).pathname === endpoint,
              { timeout: 15_000 },
            );
      await navigation.getByRole('link', { name: label, exact: true }).click();
      await expect(
        page.getByRole('heading', { name: label, exact: true }),
      ).toBeVisible();
      if (
        label === 'Inventory' &&
        new URL(page.url()).searchParams.get('store') !== north
      ) {
        await page.getByLabel('Current store').selectOption(north);
      }
      if (response) assert.equal((await response).status(), 200);
      else
        await expect(
          page.getByRole('link', { name: 'Demo North', exact: true }),
        ).toBeVisible();
      console.log(`${label} rendered with live data`);
    }
    await requireReads([
      '/api/v1/analytics/daily-sales',
      '/api/v1/analytics/daily-orders',
      '/api/v1/analytics/top-products',
      '/api/v1/inventory/low-stock',
    ]);
    await expect(
      page.getByRole('region', { name: 'Confirmed sales', exact: true }),
    ).toBeVisible();
    await expect(
      page.getByRole('region', { name: 'Daily orders' }),
    ).toBeVisible();

    step = 'store details, inventory movements, and order creation reads';
    await navigation.getByRole('link', { name: 'Stores', exact: true }).click();
    await page.getByRole('link', { name: 'Demo North', exact: true }).click();
    await requireReads([`/api/v1/stores/${north}`]);
    await expect(
      page.getByRole('heading', { name: 'Store information' }),
    ).toBeVisible();
    await page.getByRole('link', { name: 'View store inventory' }).click();
    await page.getByRole('link', { name: 'Movement history' }).click();
    await requireReads(['/api/v1/inventory/movements']);
    await expect(
      page.getByRole('heading', { name: 'Inventory Movement History' }),
    ).toBeVisible();
    await navigation.getByRole('link', { name: 'Orders', exact: true }).click();
    await page.getByRole('link', { name: 'Create order' }).click();
    await expect(
      page.getByRole('heading', { name: 'Create order' }),
    ).toBeVisible();
    await page.getByLabel('Order store').selectOption(north);
    await page.getByRole('button', { name: 'Add product' }).click();
    await expect(
      page.getByRole('dialog', { name: 'Add a product' }),
    ).toBeVisible();
    await requireReads([`/api/v1/stores/${north}/products`]);
    await page.keyboard.press('Escape');
    console.log(
      'Store details, movement history and order creation catalog loaded through the real API',
    );

    step = 'account settings and hosted profile';
    await page.getByRole('button', { name: /^User menu for / }).click();
    await page.getByRole('menuitem', { name: 'Settings' }).click();
    await expect(page.getByText('Onboarding complete')).toBeVisible();
    await expect(page.getByText('manager', { exact: true })).toBeVisible();
    const manage = page.getByRole('link', {
      name: /Manage profile and password/,
    });
    await expect(manage).toHaveAttribute('href', issuer + '/account/');
    const popup = context.waitForEvent('page');
    await manage.click();
    const hosted = await popup;
    await hosted.waitForURL(issuer + '/account/**');
    await expect(hosted.locator('main')).toBeVisible();
    await hosted.close();
    console.log(
      'Settings resolved the manager role and opened the Keycloak account console',
    );

    step = 'provider logout and protected redirect';
    const logoutRequest = page.waitForRequest((request) =>
      request.url().startsWith(metadata.end_session_endpoint),
    );
    await page.getByRole('button', { name: /^User menu for / }).click();
    await page.getByRole('menuitem', { name: 'Sign out' }).click();
    const logoutResponse = await (await logoutRequest).response();
    assert.ok(logoutResponse && logoutResponse.status() < 400);
    await page.waitForURL(
      (url) =>
        url.pathname === '/signed-out' ||
        url.pathname ===
          '/realms/retailflow-dev/protocol/openid-connect/logout',
    );
    if (new URL(page.url()).origin === new URL(issuer).origin) {
      await page.locator('#kc-logout').click();
    }
    await expect(
      page.getByRole('heading', { name: 'Signed out' }),
    ).toBeVisible();
    await page.goto(`${web}/app/orders`);
    await expect(
      page.getByRole('heading', { name: 'Sign in to RetailFlow' }),
    ).toBeVisible();
    console.log(
      'Provider sign-out returned to RetailFlow and blocked protected navigation',
    );
  } catch {
    const current = page ? URL.parse(page.url()) : null;
    if (current)
      console.error(`Last page: ${current.origin}${current.pathname}`);
    throw new Error(
      `Live check failed at ${step}. Browser credentials and session details were omitted.`,
    );
  } finally {
    await browser.close();
  }
}

main().catch(({ message }) => {
  console.error(message);
  process.exitCode = 1;
});
