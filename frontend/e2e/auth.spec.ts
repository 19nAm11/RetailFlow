import { createHash, generateKeyPairSync, sign } from 'node:crypto';
import { expect, test } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';
import type { Page } from '@playwright/test';

const issuer = 'https://identity.retailflow.test/';
const clientId = 'retailflow-browser-test';
const origin = 'http://localhost:4175';
const accessToken = 'retailflow-fixture-access-token';
const refreshToken = 'retailflow-fixture-refresh-token';
const { privateKey } = generateKeyPairSync('rsa', { modulusLength: 2048 });

async function auditMobile(page: Page, width = 320) {
  const viewport = page.viewportSize()!;
  try {
    await page.setViewportSize({ width, height: 800 });
    const overflowing = await page.evaluate(() => {
      const viewport = document.documentElement.clientWidth;
      return Array.from(document.querySelectorAll('main *'))
        .filter(
          (element) =>
            element.getBoundingClientRect().right > viewport + 1 &&
            !element.closest('[role="region"][tabindex="0"]'),
        )
        .slice(0, 15)
        .map((element) => ({
          tag: element.tagName,
          className: element.className,
        }));
    });
    await expect
      .poll(() => page.evaluate(() => document.documentElement.scrollWidth), {
        message: `Overflowing content: ${JSON.stringify(overflowing)}`,
      })
      .toBeLessThanOrEqual(width);
    const result = await new AxeBuilder({ page })
      .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
      .analyze();
    expect(
      result.violations.map(({ id, nodes }) => ({
        id,
        targets: nodes.map((node) => node.target),
      })),
    ).toEqual([]);
  } finally {
    await page.setViewportSize(viewport);
  }
}

function token(nonce: string, claimAdmin = false) {
  const iat = Math.floor(Date.now() / 1000);
  const payload = {
    iss: issuer,
    aud: clientId,
    sub: 'fixture-user',
    iat,
    exp: iat + 300,
    nonce,
    name: 'Casey Rivera',
    ...(claimAdmin
      ? {
          roles: ['admin'],
          isAdmin: true,
          memberships: [{ storeId: northId, role: 'manager' }],
        }
      : {}),
    sid: 'fixture-provider-session',
  };
  const encode = (value: unknown) =>
    Buffer.from(JSON.stringify(value)).toString('base64url');
  const input = `${encode({ alg: 'RS256', typ: 'JWT' })}.${encode(payload)}`;
  return `${input}.${sign('RSA-SHA256', Buffer.from(input), privateKey).toString('base64url')}`;
}

async function provider(
  page: Page,
  options: {
    expiresIn?: number;
    accountStatus?: number | (() => number);
    onboarding?: 'pending' | 'verifyEmail' | 'completeProfile';
    noStore?: boolean;
    wrongNonce?: boolean;
    claimAdmin?: boolean;
    missingLogout?: boolean;
    admin?: boolean;
    inventoryStoreId?: string | (() => string | undefined);
  } = {},
) {
  let authorization: URL | undefined;
  let logout: URL | undefined;
  let exchanges = 0;
  const headers = { 'Access-Control-Allow-Origin': origin };
  // Page-level store fixtures override this baseline. Unspecified directory
  // reads must stay in the fixture context even when the real API is running.
  await page
    .context()
    .route('**/api/v1/stores?*', (route) =>
      route.fulfill({ json: { items: [], nextCursor: null } }),
    );
  await page.route(`${issuer}**`, async (route) => {
    const url = new URL(route.request().url());
    switch (url.pathname) {
      case '/.well-known/openid-configuration':
        return route.fulfill({
          headers,
          json: {
            issuer,
            authorization_endpoint: `${issuer}authorize`,
            token_endpoint: `${issuer}oauth/token`,
            ...(options.missingLogout
              ? {}
              : { end_session_endpoint: `${issuer}oidc/logout` }),
            code_challenge_methods_supported: ['S256'],
          },
        });
      case '/authorize': {
        authorization = url;
        const callback = new URL(url.searchParams.get('redirect_uri') ?? '');
        expect(callback.href).toBe(`${origin}/auth/callback`);
        callback.searchParams.set('code', 'fixture-authorization-code');
        callback.searchParams.set('state', url.searchParams.get('state') ?? '');
        return route.fulfill({
          status: 302,
          headers: { location: callback.href },
        });
      }
      case '/oauth/token': {
        exchanges++;
        const body = new URLSearchParams(route.request().postData() ?? '');
        expect(body.get('grant_type')).toBe('authorization_code');
        expect(body.get('code')).toBe('fixture-authorization-code');
        expect(body.get('client_id')).toBe(clientId);
        expect(body.has('client_secret')).toBe(false);
        const challenge = createHash('sha256')
          .update(body.get('code_verifier') ?? '')
          .digest('base64url');
        expect(challenge).toBe(
          authorization?.searchParams.get('code_challenge'),
        );
        return route.fulfill({
          headers,
          json: {
            id_token: token(
              options.wrongNonce
                ? 'wrong-nonce'
                : (authorization?.searchParams.get('nonce') ?? ''),
              options.claimAdmin,
            ),
            access_token: accessToken,
            refresh_token: refreshToken,
            expires_in: options.expiresIn ?? 300,
            token_type: 'Bearer',
            scope: 'openid profile',
          },
        });
      }
      case '/oidc/logout': {
        logout = url;
        const target = url.searchParams.get('post_logout_redirect_uri');
        expect(target).toBe(`${origin}/signed-out`);
        return route.fulfill({ status: 302, headers: { location: target! } });
      }
      default:
        return route.fulfill({ status: 404, headers });
    }
  });
  await page.route('**/api/v1/users/onboarding', async (route) => {
    expect(route.request().method()).toBe('POST');
    expect(route.request().postData()).toBeNull();
    expect(route.request().headers().authorization).toBe(
      `Bearer ${accessToken}`,
    );
    return options.onboarding
      ? route.fulfill({ json: { status: options.onboarding } })
      : route.fulfill({ status: 403 });
  });
  await page.route('**/api/v1/users/me', async (route) => {
    expect(route.request().headers().authorization).toBe(
      `Bearer ${accessToken}`,
    );
    const membershipStore =
      typeof options.inventoryStoreId === 'function'
        ? options.inventoryStoreId()
        : (options.inventoryStoreId ??
          (options.noStore || options.admin ? undefined : northId));
    const status =
      typeof options.accountStatus === 'function'
        ? options.accountStatus()
        : (options.accountStatus ?? 200);
    return route.fulfill(
      status === 200
        ? {
            json: {
              id: '6b1ba994-e470-48e4-ba1b-cc7d122e75ac',
              createdAt: '2026-05-01T00:00:00Z',
              isAdmin: options.admin ?? false,
              emailVerified: true,
              globalStorePermissions: options.admin
                ? ['storeRead', 'inventoryAuditRead']
                : [],
              memberships: membershipStore
                ? [
                    {
                      userId: '6b1ba994-e470-48e4-ba1b-cc7d122e75ac',
                      storeId: membershipStore,
                      role: options.inventoryStoreId ? 'manager' : 'viewer',
                      grantedAt: '2026-05-01T00:00:00Z',
                      permissions: !options.inventoryStoreId
                        ? ['storeRead']
                        : [
                            'storeRead',
                            'orderWrite',
                            'inventoryWrite',
                            'inventoryAuditRead',
                          ],
                    },
                  ]
                : [],
            },
          }
        : {
            status,
            contentType: 'application/problem+json',
            body: JSON.stringify({
              detail: 'Fixture problem details',
              code: status === 403 ? 'forbidden' : 'authentication-required',
            }),
          },
    );
  });
  return {
    authorization: () => authorization,
    logout: () => logout,
    exchanges: () => exchanges,
  };
}

test('demo sign-up leads to provider sign-in and a pending account without a role picker', async ({
  page,
}) => {
  const fixture = await provider(page, {
    accountStatus: 403,
    onboarding: 'pending',
    claimAdmin: true,
  });
  const calls: string[] = [];
  page.on('request', (request) => {
    const url = new URL(request.url());
    if (url.pathname.startsWith('/api/'))
      calls.push(request.method() + ' ' + url.pathname + url.search);
  });
  await page.goto('/demo');
  await page.getByRole('link', { name: 'Sign Up' }).click();
  await expect(page).toHaveURL('/register');
  await expect(page.getByText('Invitation only')).toBeVisible();
  await expect(page.locator('main form,main input,main select')).toHaveCount(0);
  await page
    .getByRole('main')
    .getByRole('link', { name: 'Continue to sign in' })
    .click();
  expect(calls).toEqual([]);
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(page.getByText(/pending approval/)).toBeVisible();
  expect(calls).toEqual([
    'GET /api/v1/users/me',
    'POST /api/v1/users/onboarding',
  ]);
  expect(fixture.exchanges()).toBe(1);
  await expect(page.getByRole('navigation', { name: 'Workspace' })).toHaveCount(
    0,
  );
  await page.getByRole('button', { name: 'Sign out' }).click();
  await expect(page).toHaveURL('/signed-out');
});

test('viewer cannot gain order or admin controls via provider roles or the URL', async ({
  page,
}) => {
  await provider(page, { claimAdmin: true });
  const writes: string[] = [];
  page.on('request', (request) => {
    const url = new URL(request.url());
    if (url.pathname.startsWith('/api/') && request.method() !== 'GET')
      writes.push(url.pathname);
  });
  await page.goto('/app/orders/new?role=manager&isAdmin=true&store=' + northId);
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(
    page.getByText(/does not have permission to create orders/),
  ).toBeVisible();
  await expect(page.getByRole('button', { name: 'Add product' })).toHaveCount(
    0,
  );
  await page
    .getByRole('navigation', { name: 'Workspace' })
    .getByRole('link', { name: 'Stores' })
    .click();
  await expect(
    page.getByRole('heading', { name: 'Stores', exact: true }),
  ).toBeVisible();
  await expect(
    page.getByRole('button', { name: /add store|create store/i }),
  ).toHaveCount(0);
  await page.getByRole('button', { name: /User menu for/ }).click();
  await page.getByRole('menuitem', { name: 'Settings' }).click();
  await expect(page.getByText('viewer', { exact: true })).toBeVisible();
  await expect(page.getByText('Administrator', { exact: true })).toHaveCount(0);
  expect(writes).toEqual([]);
});

test('network loss during onboarding stays closed and retries only on request', async ({
  page,
}) => {
  await provider(page, { accountStatus: 403, onboarding: 'pending' });
  let attempts = 0;
  await page.route('**/api/v1/users/onboarding', (route) =>
    ++attempts === 1 ? route.abort('connectionreset') : route.fallback(),
  );
  await page.goto('/app');
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(
    page.getByRole('heading', { name: 'Couldn’t verify access' }),
  ).toBeVisible();
  await expect(page.getByRole('navigation', { name: 'Workspace' })).toHaveCount(
    0,
  );
  expect(attempts).toBe(1);
  await page.getByRole('button', { name: 'Try again' }).click();
  await expect(page.getByText(/pending approval/)).toBeVisible();
  expect(attempts).toBe(2);
});

test('keeps a verified invitation pending until a fresh profile confirms approval', async ({
  page,
}) => {
  let status = 403;
  const paths: string[] = [];
  page.on('request', (request) => {
    const { pathname } = new URL(request.url());
    if (pathname.startsWith('/api/')) paths.push(pathname);
  });
  await provider(page, { accountStatus: () => status, onboarding: 'pending' });
  await page.goto('/app/settings');
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(
    page.getByRole('heading', { name: 'Welcome to RetailFlow' }),
  ).toBeVisible();
  await expect(page.getByText(/pending approval/)).toBeVisible();
  await auditMobile(page);
  expect(paths).toEqual(['/api/v1/users/me', '/api/v1/users/onboarding']);
  status = 200;
  await page.getByRole('button', { name: 'Check access' }).click();
  await expect(page.getByText('Onboarding complete')).toBeVisible();
  await expect(
    page.getByRole('heading', { level: 1, name: 'Settings' }),
  ).toBeFocused();
  await expect(page.getByText('Verified', { exact: true })).toBeVisible();
  await expect(page.getByText('viewer', { exact: true })).toBeVisible();
  expect(paths.filter((path) => path.endsWith('/onboarding'))).toHaveLength(1);
  await auditMobile(page);
});

for (const [step, title] of [
  ['verifyEmail', 'Verify your email'],
  ['completeProfile', 'Complete your profile'],
  ['noStore', 'No store access'],
] as const) {
  test(`${step} shows next steps without opening a business screen`, async ({
    page,
  }) => {
    await provider(
      page,
      step === 'noStore'
        ? { noStore: true }
        : { accountStatus: 403, onboarding: step },
    );
    await page.goto('/app/orders');
    await page.getByRole('button', { name: 'Continue to sign in' }).click();
    await expect(page.getByRole('heading', { name: title })).toBeVisible();
    await expect(page.getByRole('heading', { name: 'Orders' })).toHaveCount(0);
    await page.getByRole('button', { name: 'Sign out' }).click();
    await expect(page).toHaveURL('/signed-out');
  });
}

test('does not automatically retry onboarding or display sensitive errors', async ({
  page,
}) => {
  await provider(page, { accountStatus: 403 });
  let attempts = 0;
  await page.route('**/api/v1/users/onboarding', (route) => {
    attempts++;
    return route.fulfill({
      status: 429,
      json: { detail: 'sensitive provider diagnostic' },
    });
  });
  await page.goto('/login');
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(page.getByText(/Wait a minute/)).toBeVisible();
  await expect(page.getByText('sensitive provider diagnostic')).toHaveCount(0);
  expect(attempts).toBe(1);
});

test('opens password recovery through an interactive provider login', async ({
  page,
}) => {
  const fixture = await provider(page);
  await page.goto('/login');
  await page.getByText('Forgot your password?').click();
  await page.getByRole('button', { name: 'Open provider sign-in' }).click();
  await expect(page).toHaveURL('/app');
  expect(fixture.authorization()?.searchParams.get('prompt')).toBe('login');
});

test('uses PKCE, restores a protected link, keeps tokens in memory and signs out at the provider', async ({
  page,
}) => {
  const fixture = await provider(page);
  await page.goto('/orders?store=queens-north');
  await expect(
    page.getByRole('heading', { name: 'Sign in to RetailFlow' }),
  ).toBeVisible();
  await auditMobile(page);
  await expect(
    page.getByRole('heading', { name: 'Orders', exact: true }),
  ).toHaveCount(0);
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(page).toHaveURL(`${origin}/app/orders?store=queens-north`);
  await expect(
    page.getByRole('heading', { level: 1, name: 'Orders' }),
  ).toBeFocused();
  await expect(
    page.getByRole('heading', { name: 'Orders', exact: true }),
  ).toBeVisible();
  await expect(
    page.getByRole('button', { name: 'User menu for Casey Rivera' }),
  ).toBeVisible();
  const query = fixture.authorization()?.searchParams;
  expect(query?.get('response_type')).toBe('code');
  expect(query?.get('code_challenge_method')).toBe('S256');
  expect(query?.get('audience')).toBe('retailflow-api-test');
  expect(query?.get('state')).toBeTruthy();
  expect(query?.get('nonce')).toBeTruthy();
  expect(fixture.exchanges()).toBe(1);
  const storage = await page.evaluate(() =>
    JSON.stringify([localStorage, sessionStorage]),
  );
  expect(storage).not.toContain(accessToken);
  expect(storage).not.toContain(refreshToken);
  expect(storage).not.toContain('fixture-authorization-code');
  expect(await page.evaluate(() => sessionStorage.length)).toBe(0);

  await page
    .getByRole('button', { name: 'User menu for Casey Rivera' })
    .click();
  await page.getByRole('menuitem', { name: 'Sign out' }).click();
  await expect(page).toHaveURL(`${origin}/signed-out`);
  await expect(page.getByRole('link', { name: 'Return home' })).toHaveAttribute(
    'href',
    '/',
  );
  await expect(
    page.getByRole('heading', { name: 'Signed out', exact: true }),
  ).toBeVisible();
  await auditMobile(page);
  expect(fixture.logout()?.searchParams.get('client_id')).toBe(clientId);
  expect(fixture.logout()?.searchParams.get('logout_hint')).toBe(
    'fixture-provider-session',
  );
  expect(fixture.logout()?.searchParams.has('id_token_hint')).toBe(false);
  await page.goto('/orders');
  await expect(
    page.getByRole('heading', { name: 'Sign in to RetailFlow' }),
  ).toBeVisible();
});

test('ends the session on expiry and offers sign-in back to the same route', async ({
  page,
}) => {
  await provider(page, { expiresIn: 3 });
  await page.goto('/app/inventory');
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(
    page.getByRole('heading', { name: 'Inventory', exact: true }),
  ).toBeVisible();
  await expect(
    page.getByRole('heading', { name: 'Sign in again' }),
  ).toBeVisible({ timeout: 8000 });
  await expect(page).toHaveURL(
    /\/login\?returnTo=%2Fapp%2Finventory&reason=session-expired$/,
  );
  await page.reload();
  await expect(
    page.getByRole('heading', { name: 'Sign in again' }),
  ).toBeVisible();
});

for (const status of [401, 403]) {
  test(`blocks the workspace when the API returns ${status}`, async ({
    page,
  }) => {
    await provider(page, { accountStatus: status });
    await page.goto('/app/analytics');
    await page.getByRole('button', { name: 'Continue to sign in' }).click();
    await expect(
      page.getByRole('heading', {
        name: status === 401 ? 'Sign in again' : 'Access denied',
      }),
    ).toBeVisible();
    await expect(
      page.getByRole('heading', { name: 'Analytics', exact: true }),
    ).toHaveCount(0);
  });
}

test('rejects an unsolicited callback and removes its parameters', async ({
  page,
}) => {
  const fixture = await provider(page);
  await page.goto('/auth/callback?code=invalid&state=unknown');
  await expect(
    page.getByRole('heading', { name: 'Sign-in didn’t complete' }),
  ).toBeVisible();
  await expect(page).toHaveURL(`${origin}/auth/callback`);
  expect(fixture.exchanges()).toBe(0);
});

test('retries an unavailable account check and requires fresh authorization after reload', async ({
  page,
}) => {
  let available = false;
  await provider(page, { accountStatus: () => (available ? 200 : 503) });
  await page.goto('/products');
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(
    page.getByRole('heading', { name: 'Couldn’t verify access' }),
  ).toBeVisible();
  await expect(
    page.getByRole('heading', { name: 'Products', exact: true }),
  ).toHaveCount(0);
  available = true;
  await page.getByRole('button', { name: 'Try again' }).click();
  await expect(
    page.getByRole('heading', { name: 'Products', exact: true }),
  ).toBeVisible();
  await page.reload();
  await expect(
    page.getByRole('heading', { name: 'Sign in to RetailFlow' }),
  ).toBeVisible();
  await expect(page).toHaveURL(/\/login\?returnTo=%2Fapp%2Fproducts$/);
});

test('rejects an ID token with the wrong nonce', async ({ page }) => {
  await provider(page, { wrongNonce: true });
  await page.goto('/orders');
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(
    page.getByRole('heading', { name: 'Sign-in didn’t complete' }),
  ).toBeVisible();
  await expect(
    page.getByRole('heading', { name: 'Orders', exact: true }),
  ).toHaveCount(0);
});

test('keeps the workspace locked if provider logout fails', async ({
  page,
}) => {
  await provider(page, { missingLogout: true });
  await page.goto('/orders');
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await page
    .getByRole('button', { name: 'User menu for Casey Rivera' })
    .click();
  await page.getByRole('menuitem', { name: 'Sign out' }).click();
  await expect(
    page.getByText(
      'RetailFlow cleared your session. Your identity provider’s sign-out could not be confirmed.',
    ),
  ).toBeVisible();
  await page.goto('/orders');
  await expect(
    page.getByRole('heading', { name: 'Sign in to RetailFlow' }),
  ).toBeVisible();
});

const northId = 'a8db839d-c124-4ab3-9a0f-9acfd96cd222';
const southId = '831daa2d-b2db-420f-96a7-ad2208ff382c';
const lowProduct = 'ebb5224c-6cba-4b17-b828-1b049efe8851';
const storeFixture = (
  id: string,
  code: string,
  name: string,
  isActive = true,
) => ({
  id,
  code,
  name,
  isActive,
  city: 'Tampa',
  countryCode: 'US',
  region: 'FL',
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-02T00:00:00Z',
});

async function openOverview(page: Page, path = '/app') {
  await provider(page);
  await page.goto(path);
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(
    page.getByRole('heading', { name: 'Dashboard overview' }),
  ).toBeVisible();
}

test('loads authorized dashboard data, preserves cents and updates only sales when changing the period', async ({
  page,
}) => {
  let releaseSales!: () => void;
  const pendingSales = new Promise<void>((resolve) => {
    releaseSales = resolve;
  });
  const salesRequests: URL[] = [];
  const operationsRequests: URL[] = [];
  const orderRequests: URL[] = [];
  await page.route('**/api/v1/stores?*', async (route) => {
    const cursor = new URL(route.request().url()).searchParams.get('cursor');
    await route.fulfill({
      json: cursor
        ? {
            items: [storeFixture(southId, 'SOUTH', 'Live South')],
            nextCursor: null,
          }
        : {
            items: [storeFixture(northId, 'NORTH', 'Live North')],
            nextCursor: 'second-page',
          },
    });
  });
  await page.route('**/api/v1/analytics/sales?*', async (route) => {
    const url = new URL(route.request().url());
    salesRequests.push(url);
    expect(route.request().headers().authorization).toBe(
      `Bearer ${accessToken}`,
    );
    await pendingSales;
    await route.fulfill({
      contentType: 'application/json',
      body:
        url.searchParams.get('storeIds') === southId
          ? '{"completedOrders":1,"completedSalesUsd":12.50}'
          : '{"completedOrders":8,"completedSalesUsd":9999999999990000.01}',
    });
  });
  await page.route('**/api/v1/analytics/operations?*', async (route) => {
    const url = new URL(route.request().url());
    operationsRequests.push(url);
    await route.fulfill({
      json: {
        activeReservations: 4,
        lowStock:
          url.searchParams.get('storeIds') === southId
            ? []
            : [
                {
                  storeId: northId,
                  productId: lowProduct,
                  sku: 'LOW-01',
                  name: 'Ceramic lamp',
                  onHand: 5,
                  reserved: 3,
                  available: 2,
                  reorderThreshold: 4,
                },
              ],
        hasMoreLowStock: false,
      },
    });
  });
  await page.route('**/api/v1/orders?*', async (route) => {
    const url = new URL(route.request().url());
    orderRequests.push(url);
    await route.fulfill({
      json: {
        items: url.searchParams.has('storeId')
          ? []
          : [
              {
                id: 'c8a7c768-817d-4a48-8e32-7974549e2001',
                storeId: northId,
                status: 'reserved',
                createdAt: '2026-12-01T20:05:00Z',
                expiresAt: '2026-12-01T20:20:00Z',
                closedAt: null,
                totalAmount: 2.19,
                currency: 'USD',
              },
            ],
        nextCursor: null,
      },
    });
  });
  await openOverview(page);
  await expect(
    page.getByText('Loading confirmed sales and orders…'),
  ).toBeVisible();
  await expect(page.getByText('Ceramic lamp')).toBeVisible();
  await expect(page.getByText('#c8a7c768')).toBeVisible();
  releaseSales();
  await expect(page.getByText('$9,999,999,999,990,000.01')).toBeVisible();
  await expect(
    page.getByText('All stores you can access · 2 stores'),
  ).toBeVisible();
  await expect(
    page.getByRole('heading', { name: 'Active reservations' }),
  ).toBeVisible();
  expect(salesRequests[0]?.searchParams.get('storeIds')).toBe(
    `${northId},${southId}`,
  );
  expect(orderRequests[0]?.searchParams.has('storeId')).toBe(false);
  expect(orderRequests[0]?.searchParams.get('sort')).toBe('-createdAt');

  await page.getByLabel('Reporting period').selectOption('30');
  await expect.poll(() => salesRequests.length).toBe(2);
  const firstFrom = new Date(salesRequests[0]?.searchParams.get('from') ?? '');
  const nextFrom = new Date(salesRequests[1]?.searchParams.get('from') ?? '');
  expect(firstFrom.valueOf() - nextFrom.valueOf()).toBe(
    23 * 24 * 60 * 60 * 1000,
  );
  expect(orderRequests).toHaveLength(1);
  expect(operationsRequests).toHaveLength(1);

  await page.getByLabel('Current store').selectOption(southId);
  await expect(page.getByText('Live South · SOUTH')).toBeVisible();
  await expect(page.getByText('$12.50')).toBeVisible();
  await expect(
    page.getByText('No low-stock products in this scope.'),
  ).toBeVisible();
  await expect(page.getByText('No recent orders in this scope.')).toBeVisible();
  expect(orderRequests.at(-1)?.searchParams.get('storeId')).toBe(southId);
  expect(operationsRequests.at(-1)?.searchParams.get('storeIds')).toBe(southId);
});

test('keeps successful panels visible when sales fail and recovers with retry', async ({
  page,
}) => {
  let salesAvailable = false;
  await page.route('**/api/v1/stores?*', (route) =>
    route.fulfill({
      json: {
        items: [storeFixture(northId, 'NORTH', 'Live North')],
        nextCursor: null,
      },
    }),
  );
  await page.route('**/api/v1/analytics/sales?*', (route) =>
    route.fulfill(
      salesAvailable
        ? { json: { completedOrders: 0, completedSalesUsd: 0 } }
        : { status: 503, headers: { 'Retry-After': '3' } },
    ),
  );
  await page.route('**/api/v1/analytics/operations?*', (route) =>
    route.fulfill({
      json: {
        activeReservations: 3,
        lowStock: [],
        hasMoreLowStock: false,
      },
    }),
  );
  await page.route('**/api/v1/orders?*', (route) =>
    route.fulfill({ json: { items: [], nextCursor: null } }),
  );

  await openOverview(page, `/app?store=${northId}`);
  await expect(page.getByRole('alert')).toContainText(
    'Couldn’t load confirmed sales and orders.',
  );
  await expect(
    page.getByText('No low-stock products in this scope.'),
  ).toBeVisible();
  salesAvailable = true;
  await page
    .getByRole('button', { name: 'Retry confirmed sales and orders' })
    .click();
  await expect(page.getByText('$0.00')).toBeVisible();
  await expect(
    page.getByText('No sales confirmed in this window.'),
  ).toBeVisible();
  await expect(
    page.getByText('Loaded', { exact: false }).first(),
  ).toBeVisible();
});

test('does not request metrics for an unlisted store or a user without visible stores', async ({
  page,
}) => {
  let requests = 0;
  await page.route('**/api/v1/analytics/**', (route) => {
    requests++;
    return route.abort();
  });
  await page.route('**/api/v1/orders?*', (route) => {
    requests++;
    return route.abort();
  });
  await page.route('**/api/v1/stores?*', (route) =>
    route.fulfill({ json: { items: [], nextCursor: null } }),
  );
  await openOverview(page, `/app?store=${northId}`);
  await expect(
    page.getByText('No stores are available for this account.'),
  ).toBeVisible();
  expect(requests).toBe(0);
});

test('loads the store directory, pages with the server cursor, filters, and restores the list from details', async ({
  page,
}) => {
  const requestUrls: URL[] = [];
  const north = storeFixture(northId, 'NORTH', 'Market North');
  const south = storeFixture(southId, 'SOUTH', 'Market South');
  let releaseList!: () => void;
  const firstPage = new Promise<void>((resolve) => {
    releaseList = resolve;
  });
  await provider(page);
  await page.route('**/api/v1/stores?*', async (route) => {
    const url = new URL(route.request().url());
    requestUrls.push(url);
    expect(route.request().headers().authorization).toBe(
      `Bearer ${accessToken}`,
    );
    await firstPage;
    if (url.searchParams.has('search')) {
      expect(url.searchParams.has('cursor')).toBe(false);
      expect(url.searchParams.get('isActive')).toBe('true');
      const items = url.searchParams.get('search') === 'Market' ? [north] : [];
      return route.fulfill({ json: { items, nextCursor: null } });
    }
    if (url.searchParams.get('cursor') === 'opaque+/=token')
      return route.fulfill({ json: { items: [south], nextCursor: null } });
    return route.fulfill({
      json: { items: [north], nextCursor: 'opaque+/=token' },
    });
  });
  await page.route(`**/api/v1/stores/${northId}`, (route) =>
    route.fulfill({ json: north }),
  );
  await page.goto('/stores');
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(page.getByText('Loading stores…')).toBeVisible();
  releaseList();
  await expect(
    page.getByRole('link', { name: 'Market North', exact: true }),
  ).toBeVisible();
  await expect(page.getByRole('button', { name: 'Add store' })).toHaveCount(0);
  await page.getByRole('button', { name: 'Load more stores' }).click();
  await expect(page.getByText('Showing 2 stores')).toBeVisible();
  await expect(page.getByRole('row', { name: /Market South/ })).toContainText(
    'Active',
  );
  expect(requestUrls[1]?.searchParams.get('cursor')).toBe('opaque+/=token');

  await page.getByLabel('Search stores').fill('Market');
  await page.getByLabel('Store status').selectOption('active');
  await page.getByRole('button', { name: 'Apply filters' }).click();
  await expect(page).toHaveURL(/\/stores\?search=Market&status=active$/);
  await expect(page.getByText('Showing 1 store')).toBeVisible();
  await page
    .getByRole('link', { name: 'View details for Market North' })
    .click();
  await expect(
    page.getByRole('heading', { name: 'Market North', level: 1 }),
  ).toBeVisible();
  await expect(
    page
      .getByRole('navigation', { name: 'Workspace' })
      .getByRole('link', { name: 'Stores' }),
  ).toHaveAttribute('aria-current', 'page');
  await expect(page.getByRole('button', { name: 'Edit store' })).toHaveCount(0);
  await expect(
    page.getByRole('link', { name: 'View store overview' }),
  ).toHaveAttribute('href', `/app?store=${northId}`);
  await page.getByRole('link', { name: 'Back to stores' }).click();
  await expect(page.getByLabel('Search stores')).toHaveValue('Market');
  await expect(page.getByLabel('Store status')).toHaveValue('active');
  await page.getByLabel('Search stores').fill('Missing');
  await page.getByRole('button', { name: 'Apply filters' }).click();
  await expect(page.getByText('No stores match your filters.')).toBeVisible();
});

test('restores a protected store link and handles a forbidden detail without showing metadata', async ({
  page,
}) => {
  await provider(page);
  await page.route(`**/api/v1/stores/${southId}`, (route) =>
    route.fulfill({ status: 403 }),
  );
  await page.goto(`/stores/${southId}`);
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(page).toHaveURL(`${origin}/app/stores/${southId}`);
  await expect(
    page.getByRole('alert').filter({ hasText: 'You don’t have permission' }),
  ).toBeVisible();
  await expect(
    page.getByRole('heading', { name: 'Store information' }),
  ).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Try again' })).toHaveCount(0);
});

test('lets an MFA-authorized admin create, edit, and deactivate stores through the API', async ({
  page,
}) => {
  let current = storeFixture(northId, 'NORTH', 'Market North');
  const updates: unknown[] = [];
  await provider(page, { admin: true });
  await page.route('**/api/v1/stores**', async (route) => {
    const request = route.request();
    if (request.method() === 'POST') {
      expect(request.postDataJSON()).toEqual({
        code: 'NORTH',
        name: 'Market North',
        city: 'Tampa',
        region: null,
        countryCode: 'US',
      });
      return route.fulfill({ status: 201, json: current });
    }
    if (request.method() === 'PATCH') {
      const changes = request.postDataJSON();
      updates.push(changes);
      current = { ...current, ...changes };
      return route.fulfill({ json: current });
    }
    return route.fulfill({
      json: new URL(request.url()).pathname.endsWith(northId)
        ? current
        : { items: [], nextCursor: null },
    });
  });
  await page.goto('/stores');
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await page.getByRole('button', { name: 'Add store' }).click();
  const add = page.getByRole('dialog', { name: 'Add store' });
  await add.getByLabel('Store code').fill('NORTH');
  await add.getByLabel('Store name').fill('Market North');
  await add.getByLabel('City', { exact: true }).fill('Tampa');
  await add.getByLabel('Country code').fill('US');
  await add.getByRole('button', { name: 'Save store' }).click();

  await expect(page).toHaveURL(`${origin}/app/stores/${northId}`);
  await page.getByRole('button', { name: 'Edit store' }).click();
  const edit = page.getByRole('dialog', { name: 'Edit store' });
  await expect(edit.getByLabel('Store name')).toBeFocused();
  await expect(edit.getByLabel('Store code')).toHaveCount(0);
  await edit.getByRole('button', { name: 'Save store' }).click();
  await expect(edit).toBeHidden();
  expect(updates).toHaveLength(0);
  await page.getByRole('button', { name: 'Edit store' }).click();
  await edit.getByLabel('Store name').fill('North Express');
  await edit.getByRole('button', { name: 'Save store' }).click();
  await expect(
    page.getByRole('heading', { name: 'North Express' }),
  ).toBeVisible();
  const deactivate = page.getByRole('button', { name: 'Deactivate store' });
  const confirmation = page.getByRole('dialog', { name: 'Deactivate store' });
  await deactivate.click();
  await expect(
    confirmation.getByRole('button', { name: 'Cancel' }),
  ).toBeFocused();
  await expect(confirmation).toContainText('prevents new reservations');
  await page.keyboard.press('Escape');
  await expect(confirmation).toBeHidden();
  await expect(deactivate).toBeFocused();
  expect(updates).toEqual([{ name: 'North Express' }]);
  await deactivate.click();
  await confirmation.getByRole('button', { name: 'Deactivate store' }).click();
  await expect(page.getByText('Inactive', { exact: true })).toBeVisible();
  await expect(
    page.getByRole('button', { name: 'Reactivate store' }),
  ).toBeVisible();
  expect(updates).toEqual([{ name: 'North Express' }, { isActive: false }]);
});

test('validates creation before sending and keeps inputs through API errors and retry', async ({
  page,
}) => {
  await provider(page, { admin: true });
  const submissions: unknown[] = [];
  let completeFirst!: () => void;
  const pending = new Promise<void>((resolve) => {
    completeFirst = resolve;
  });
  const problems = (
    route: import('@playwright/test').Route,
    status: number,
    code: string,
    detail: string,
    errors?: Record<string, string[]>,
  ) =>
    route.fulfill({
      status,
      contentType: 'application/problem+json',
      body: JSON.stringify({ code, detail, errors }),
    });

  await page.route('**/api/v1/stores**', async (route) => {
    if (route.request().method() !== 'POST') {
      return route.fulfill({
        json: new URL(route.request().url()).pathname.endsWith(northId)
          ? storeFixture(northId, 'NORTH_2', 'Market North')
          : { items: [], nextCursor: null },
      });
    }
    submissions.push(route.request().postDataJSON());
    if (submissions.length === 1) {
      await pending;
      return problems(route, 400, 'validation-failed', 'Invalid store.', {
        city: ['This city could not be accepted.'],
      });
    }
    if (submissions.length === 2)
      return problems(
        route,
        409,
        'store-code-conflict',
        'A store with this code already exists.',
      );
    return route.fulfill({
      status: 201,
      json: storeFixture(northId, 'NORTH_2', 'Market North'),
    });
  });
  await page.goto('/stores');
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await page.getByRole('button', { name: 'Add store' }).click();
  const add = page.getByRole('dialog', { name: 'Add store' });
  const code = add.getByLabel('Store code');
  const city = add.getByLabel('City', { exact: true });
  const save = add.getByRole('button', { name: 'Save store' });
  await expect(code).toBeFocused();
  await code.fill('_NORTH');
  await add.getByLabel('Store name').fill('   ');
  await add.getByLabel('Country code').fill('U1');
  await save.click();
  await expect(code).toBeFocused();
  await expect(code).toHaveAccessibleDescription(
    /Start with a letter or digit.*1 to 64 ASCII/,
  );
  await expect(add.getByLabel('Store name')).toHaveAttribute(
    'aria-invalid',
    'true',
  );
  await expect(add.getByLabel('Country code')).toHaveAttribute(
    'aria-invalid',
    'true',
  );
  await auditMobile(page);
  expect(submissions).toHaveLength(0);

  await code.fill(' north ');
  await add.getByLabel('Store name').fill(' Market North ');
  await city.fill(' Tampa ');
  await add.getByLabel('Country code').fill(' us ');
  await save.click();
  await expect(add.getByRole('button', { name: 'Saving…' })).toBeDisabled();
  await expect(code).toBeDisabled();
  await page.keyboard.press('Escape');
  await expect(add).toBeVisible();
  completeFirst();
  await expect(city).toBeFocused();
  await expect(city).toHaveAccessibleDescription(
    'This city could not be accepted.',
  );
  await expect(city).toHaveValue(' Tampa ');
  expect(submissions[0]).toEqual({
    code: 'NORTH',
    name: 'Market North',
    city: 'Tampa',
    countryCode: 'US',
    region: null,
  });

  await city.fill('Orlando');
  await save.click();
  await expect(code).toBeFocused();
  await expect(code).toHaveAccessibleDescription(
    /A store with this code already exists/,
  );
  await code.fill('north_2');
  await expect(code).not.toHaveAttribute('aria-invalid', 'true');
  await save.click();
  await expect(add).toBeHidden();
  await expect(page).toHaveURL(`${origin}/app/stores/${northId}`);
  await expect.poll(() => submissions.length).toBe(3);
});

test('refreshes store memberships after reactivation without another login', async ({
  page,
}) => {
  let store = {
    ...storeFixture(northId, 'NORTH', 'Market North'),
    isActive: false,
  };
  await provider(page, {
    admin: true,
    inventoryStoreId: () => (store.isActive ? northId : undefined),
  });
  await page.route('**/api/v1/stores?*', (route) =>
    route.fulfill({ json: { items: [store], nextCursor: null } }),
  );
  await page.route(`**/api/v1/stores/${northId}`, (route) => {
    if (route.request().method() === 'PATCH') {
      expect(route.request().postDataJSON()).toEqual({ isActive: true });
      store = { ...store, isActive: true };
    }
    return route.fulfill({ json: store });
  });
  await page.route(`**/api/v1/stores/${northId}/inventory?*`, (route) =>
    route.fulfill({ json: { items: [], nextCursor: null } }),
  );
  await page.goto(`/stores/${northId}`);
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await page.getByRole('button', { name: 'Reactivate store' }).click();
  const dialog = page.getByRole('dialog', { name: 'Reactivate store' });
  const refreshed = page.waitForResponse(
    (response) =>
      new URL(response.url()).pathname === '/api/v1/users/me' && response.ok(),
  );
  await dialog.getByRole('button', { name: 'Reactivate store' }).click();
  await refreshed;
  await expect(dialog).toBeHidden();
  await page.getByRole('link', { name: 'View store inventory' }).click();
  await expect(
    page.getByRole('heading', { name: 'Inventory', exact: true }),
  ).toBeVisible();
  await expect(
    page.getByRole('button', { name: 'Adjust stock' }),
  ).toBeVisible();
});

test('keeps an edit draft after concurrent updates and backend permission denial', async ({
  page,
}) => {
  await provider(page, { admin: true });
  let attempts = 0;
  await page.route(`**/api/v1/stores/${northId}`, (route) => {
    if (route.request().method() !== 'PATCH')
      return route.fulfill({
        json: storeFixture(northId, 'NORTH', 'Market North'),
      });
    const conflict = ++attempts === 1;
    return route.fulfill({
      status: conflict ? 409 : 403,
      contentType: 'application/problem+json',
      body: JSON.stringify({
        code: conflict ? 'store-update-conflict' : 'forbidden',
        detail: conflict
          ? 'The store changed during the update. Read its current state before retrying.'
          : 'Forbidden.',
      }),
    });
  });
  await page.goto(`/stores/${northId}`);
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await page.getByRole('button', { name: 'Edit store' }).click();
  const edit = page.getByRole('dialog', { name: 'Edit store' });
  const name = edit.getByLabel('Store name');
  const save = edit.getByRole('button', { name: 'Save store' });
  await name.fill('   ');
  await save.click();
  await expect(name).toBeFocused();
  await expect(name).toHaveAttribute('aria-invalid', 'true');
  expect(attempts).toBe(0);
  await name.fill('My draft');
  await save.click();
  await expect(edit.getByRole('alert')).toContainText(
    'The store changed during the update.',
  );
  await expect(edit.getByRole('alert')).toBeFocused();
  await expect(name).toHaveValue('My draft');
  await save.click();
  await expect(edit.getByRole('alert')).toContainText(
    'You don’t have permission to change this store.',
  );
  await expect(name).toHaveValue('My draft');
  await edit.getByRole('button', { name: 'Cancel' }).click();
  await expect(
    page.getByRole('heading', { name: 'Market North' }),
  ).toBeVisible();
  expect(attempts).toBe(2);
  await page.getByRole('button', { name: 'Deactivate store' }).click();
  const confirmation = page.getByRole('dialog', { name: 'Deactivate store' });
  await confirmation.getByRole('button', { name: 'Deactivate store' }).click();
  await expect(confirmation.getByRole('alert')).toContainText(
    'You don’t have permission to change this store.',
  );
  await expect(confirmation.getByRole('alert')).toBeFocused();
  await confirmation.getByRole('button', { name: 'Cancel' }).click();
  await expect(page.getByText('Active', { exact: true })).toBeVisible();
  expect(attempts).toBe(3);
});

test('browses the staff product catalog with exact prices, cursor pagination and server filters', async ({
  page,
}) => {
  await provider(page);
  await page.route('**/api/v1/stores?*', (route) =>
    route.fulfill({
      json: {
        items: [storeFixture(northId, 'NORTH', 'Market North')],
        nextCursor: null,
      },
    }),
  );
  const requests: URL[] = [];
  let releaseProducts!: () => void;
  const firstPage = new Promise<void>((resolve) => {
    releaseProducts = resolve;
  });
  const tote = {
    id: 'tote',
    sku: 'ACC-001',
    name: 'Canvas tote',
    unitPrice: 0,
    currency: 'USD',
    isActive: true,
  };
  const cabinet = {
    id: 'cabinet',
    sku: 'FUR-002',
    name: 'Archive cabinet',
    unitPrice: 9999999999.99,
    currency: 'USD',
    isActive: false,
  };
  await page.route(`**/api/v1/stores/${northId}/products?*`, async (route) => {
    const url = new URL(route.request().url());
    requests.push(url);
    expect(route.request().headers().authorization).toBe(
      `Bearer ${accessToken}`,
    );
    expect(url.searchParams.get('limit')).toBe('25');
    await firstPage;
    if (url.searchParams.has('search')) {
      expect(url.searchParams.has('cursor')).toBe(false);
      expect(url.searchParams.get('isActive')).toBe('false');
      expect(url.searchParams.get('sort')).toBe('-name');
      const items =
        url.searchParams.get('search') === 'Archive' ? [cabinet] : [];
      return route.fulfill({ json: { items, nextCursor: null } });
    }
    if (url.searchParams.get('cursor') === 'opaque+/=product')
      return route.fulfill({ json: { items: [cabinet], nextCursor: null } });
    expect(url.searchParams.get('sort')).toBe('sku');
    return route.fulfill({
      json: { items: [tote], nextCursor: 'opaque+/=product' },
    });
  });

  await page.goto('/products');
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(page.getByText('Loading products…')).toBeVisible();
  await expect(page.locator('tbody tr[aria-hidden="true"]')).toHaveCount(5);
  await expect(page.getByLabel('Access store')).toHaveValue(northId);
  await expect(page.getByRole('button', { name: 'Add product' })).toHaveCount(
    0,
  );
  releaseProducts();
  await expect(page.getByRole('row', { name: /Canvas tote/ })).toContainText(
    '$0.00',
  );
  await page.getByRole('button', { name: 'Load more products' }).click();
  const archiveRow = page.getByRole('row', { name: /Archive cabinet/ });
  await expect(archiveRow).toContainText('$9,999,999,999.99');
  await expect(archiveRow).toContainText('Inactive');
  await expect(
    page.getByRole('button', { name: /^Edit |^Deactivate / }),
  ).toHaveCount(0);
  expect(requests[1]?.searchParams.get('cursor')).toBe('opaque+/=product');
  await expect(page.getByText('2 products shown')).toBeVisible();

  await page.getByLabel('Search products').fill(' Archive ');
  await page.getByLabel('Status', { exact: true }).selectOption('inactive');
  await page.getByLabel('Sort by').selectOption('-name');
  await page.getByRole('button', { name: 'Apply filters' }).click();
  await expect(page).toHaveURL(
    /products\?search=Archive&status=inactive&sort=-name$/,
  );
  await expect(
    page.getByRole('heading', { name: 'Product catalog' }),
  ).toBeFocused();
  await expect(archiveRow).toBeVisible();
  await expect(page.getByRole('row', { name: /Canvas tote/ })).toHaveCount(0);

  await page.getByLabel('Search products').fill('No matching SKU');
  await page.getByRole('button', { name: 'Apply filters' }).click();
  await expect(page.getByText('No products match your filters.')).toBeVisible();
});

test('uses the admin product endpoint and recovers from a failed catalog request', async ({
  page,
}) => {
  await provider(page, { admin: true });
  let available = false;
  await page.route('**/api/v1/products?*', (route) =>
    available
      ? route.fulfill({ json: { items: [], nextCursor: null } })
      : route.fulfill({ status: 500 }),
  );
  await page.goto('/products');
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(
    page.getByRole('region', { name: 'Product catalog' }).getByRole('alert'),
  ).toContainText('Products could not be loaded.');
  await expect(page.getByLabel('Access store')).toHaveCount(0);
  available = true;
  await page.getByRole('button', { name: 'Retry' }).click();
  await expect(
    page.getByText('No products are in the catalog yet.'),
  ).toBeVisible();
});

test('admin creates, edits, and confirms product deactivation through the API', async ({
  page,
}) => {
  await provider(page, { admin: true });
  const id = 'e04dcdf4-574a-4ccc-9a57-93da3dbcbed5';
  const timestamp = '2026-12-15T00:00:00Z';
  let product:
    | {
        id: string;
        sku: string;
        name: string;
        unitPrice: number;
        description: string | null;
        currency: 'USD';
        isActive: boolean;
        createdAt: string;
        updatedAt: string;
      }
    | undefined;
  let creates = 0;
  let deactivations = 0;
  await page.route('**/api/v1/products?*', (route) => {
    const url = new URL(route.request().url());
    const items =
      product &&
      (url.searchParams.get('isActive') !== 'true' || product.isActive)
        ? [product]
        : [];
    return route.fulfill({ json: { items, nextCursor: null } });
  });
  await page.route('**/api/v1/products', (route) => {
    if (route.request().method() !== 'POST')
      throw new Error('Expected create request');
    expect(route.request().headers().authorization).toBe(
      `Bearer ${accessToken}`,
    );
    const body = route.request().postData();
    expect(body).toContain('"unitPrice":9999999999.99');
    if (++creates === 1)
      return route.fulfill({
        status: 409,
        contentType: 'application/problem+json',
        body: JSON.stringify({
          code: 'product-sku-conflict',
          detail: 'This SKU is already in use.',
        }),
      });
    expect(route.request().postDataJSON()).toEqual({
      sku: 'mug-02',
      name: 'Travel mug',
      unitPrice: 9999999999.99,
      description: 'Insulated',
    });
    product = {
      id,
      sku: 'MUG-02',
      name: 'Travel mug',
      description: 'Insulated',
      unitPrice: 9999999999.99,
      currency: 'USD',
      isActive: true,
      createdAt: timestamp,
      updatedAt: timestamp,
    };
    return route.fulfill({ status: 201, json: product });
  });
  await page.route(`**/api/v1/products/${id}`, (route) => {
    if (!product) throw new Error('Expected created product');
    if (route.request().method() === 'GET')
      return route.fulfill({ json: product });
    expect(route.request().method()).toBe('PATCH');
    const changes = route.request().postDataJSON();
    if ('isActive' in changes) {
      expect(changes).toEqual({ isActive: false });
      if (++deactivations === 1)
        return route.fulfill({
          status: 503,
          contentType: 'application/problem+json',
          body: JSON.stringify({
            detail: 'Catalog writes are temporarily unavailable.',
          }),
        });
      product = { ...product, isActive: false };
    } else {
      expect(route.request().postData()).toContain('"unitPrice":0.10');
      expect(changes).toEqual({
        name: 'Travel tumbler',
        description: null,
        unitPrice: 0.1,
      });
      product = { ...product, ...changes };
    }
    return route.fulfill({ json: product });
  });

  await page.goto('/products');
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await page.getByRole('button', { name: 'Add product' }).click();
  const create = page.getByRole('dialog', { name: 'Add product' });
  await expect(create.getByLabel('SKU')).toBeFocused();
  await auditMobile(page, 375);
  await create.getByRole('button', { name: 'Create product' }).click();
  await expect(create.getByLabel('SKU')).toHaveAttribute(
    'aria-invalid',
    'true',
  );
  expect(creates).toBe(0);
  await create.getByLabel('SKU').fill('mug-01');
  await create.getByLabel('Product name').fill('Travel mug');
  await create.getByLabel('Unit price (USD)').fill('9999999999.99');
  await create.getByLabel('Description (optional)').fill('Insulated');
  await create.getByRole('button', { name: 'Create product' }).click();
  await expect(create.getByText('This SKU is already in use.')).toBeVisible();
  await expect(create.getByLabel('SKU')).toBeFocused();
  await expect(create.getByLabel('Unit price (USD)')).toHaveValue(
    '9999999999.99',
  );
  await expect(create.getByLabel('Description (optional)')).toHaveValue(
    'Insulated',
  );
  await create.getByLabel('SKU').fill('mug-02');
  await create.getByRole('button', { name: 'Create product' }).click();
  await expect(create).toHaveCount(0);
  await expect(page.getByText('Travel mug was created.')).toBeVisible();
  await expect(page.getByRole('row', { name: /Travel mug/ })).toContainText(
    '$9,999,999,999.99',
  );

  await page.getByRole('button', { name: /Edit Travel mug/ }).click();
  const edit = page.getByRole('dialog', { name: 'Edit product' });
  await expect(edit.getByLabel('SKU')).toHaveValue('MUG-02');
  await expect(edit.getByLabel('SKU')).toHaveAttribute('readonly', '');
  await expect(edit.getByLabel('Product name')).toBeFocused();
  await edit.getByLabel('Product name').fill('Travel tumbler');
  await edit.getByLabel('Description (optional)').clear();
  await edit.getByLabel('Unit price (USD)').fill('.10');
  await edit.getByRole('button', { name: 'Save changes' }).click();
  await expect(edit).toHaveCount(0);
  const row = page.getByRole('row', { name: /Travel tumbler/ });
  await expect(row).toContainText('$0.10');

  const action = row.getByRole('button', { name: /Deactivate Travel tumbler/ });
  const confirmation = page.getByRole('dialog', { name: 'Deactivate product' });
  await action.click();
  await expect(
    confirmation.getByRole('button', { name: 'Cancel' }),
  ).toBeFocused();
  await page.keyboard.press('Escape');
  await expect(action).toBeFocused();
  expect(deactivations).toBe(0);
  await action.click();
  await confirmation
    .getByRole('button', { name: 'Deactivate product' })
    .click();
  await expect(confirmation.getByRole('alert')).toContainText(
    'RetailFlow is temporarily unavailable.',
  );
  await confirmation
    .getByRole('button', { name: 'Deactivate product' })
    .click();
  await expect(confirmation).toHaveCount(0);
  await expect(page.getByText('Travel tumbler was deactivated.')).toBeVisible();
  await expect(row).toContainText('Inactive');
  await expect(action).toHaveCount(0);
  expect(deactivations).toBe(2);
});

test('keeps the product edit draft through validation and permission errors', async ({
  page,
}) => {
  await provider(page, { admin: true });
  const product = {
    id: 'e04dcdf4-574a-4ccc-9a57-93da3dbcbed5',
    sku: 'MUG-01',
    name: 'Travel mug',
    unitPrice: 1.25,
    description: null,
    currency: 'USD',
    isActive: true,
    createdAt: '2026-12-15T00:00:00Z',
    updatedAt: '2026-12-15T00:00:00Z',
  };
  let writes = 0;
  await page.route('**/api/v1/products?*', (route) =>
    route.fulfill({ json: { items: [product], nextCursor: null } }),
  );
  await page.route(`**/api/v1/products/${product.id}`, (route) => {
    if (route.request().method() === 'GET')
      return route.fulfill({ json: product });
    const status = ++writes === 1 ? 400 : 403;
    return route.fulfill({
      status,
      contentType: 'application/problem+json',
      body: JSON.stringify(
        status === 400
          ? {
              code: 'validation-failed',
              errors: { unitPrice: ['Price could not be accepted.'] },
            }
          : { code: 'forbidden', detail: 'Forbidden.' },
      ),
    });
  });
  await page.goto('/products');
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await page.getByRole('button', { name: /Edit Travel mug/ }).click();
  const edit = page.getByRole('dialog', { name: 'Edit product' });
  await edit.getByLabel('Product name').fill('My unsaved product name');
  await edit.getByLabel('Unit price (USD)').fill('12.50');
  await edit.getByRole('button', { name: 'Save changes' }).click();
  await expect(edit.getByText('Price could not be accepted.')).toBeVisible();
  await expect(edit.getByLabel('Unit price (USD)')).toBeFocused();
  await edit.getByRole('button', { name: 'Save changes' }).click();
  await expect(edit.getByRole('alert')).toContainText(
    'You don’t have permission to change this product catalog.',
  );
  await expect(edit.getByLabel('Product name')).toHaveValue(
    'My unsaved product name',
  );
  await expect(edit.getByLabel('Unit price (USD)')).toHaveValue('12.50');
  expect(writes).toBe(2);
});

function balanceFixture(
  storeId: string,
  name: string,
  sku: string,
  productId: string,
  onHand: number,
  reserved: number,
  reorderThreshold: number,
) {
  const available = onHand - reserved;
  return {
    storeId,
    name,
    sku,
    productId,
    onHand,
    reserved,
    available,
    reorderThreshold,
    isLowStock: available <= reorderThreshold,
    unitPrice: 2.5,
    currency: 'USD',
    isActive: true,
    updatedAt: '2026-12-15T00:00:00Z',
  };
}

test('shows physical stock separately, searches server-side, and starts a fresh page when switching stores', async ({
  page,
}) => {
  await provider(page);
  await page.route('**/api/v1/stores?*', (route) =>
    route.fulfill({
      json: {
        items: [
          storeFixture(northId, 'NORTH', 'Market North'),
          storeFixture(southId, 'SOUTH', 'Market South'),
        ],
        nextCursor: null,
      },
    }),
  );
  const neverStocked = balanceFixture(
    northId,
    'Empty bin',
    'BIN-00',
    '679ef66f-0249-472a-acb3-6a797cb14ea5',
    0,
    0,
    0,
  );
  const reservedStock = balanceFixture(
    northId,
    'Insulated mug',
    'MUG-01',
    lowProduct,
    12,
    12,
    3,
  );
  const southStock = balanceFixture(
    southId,
    'Insulated mug',
    'MUG-01',
    lowProduct,
    22,
    2,
    3,
  );
  const allRequests: URL[] = [];
  const cursor = 'inventory+/=cursor';
  let releaseSouth!: () => void;
  const southPending = new Promise<void>((resolve) => {
    releaseSouth = resolve;
  });
  await page.route('**/api/v1/stores/*/inventory?*', async (route) => {
    const url = new URL(route.request().url());
    allRequests.push(url);
    const term = url.searchParams.get('search');
    const position = url.searchParams.get('cursor');
    expect(route.request().headers().authorization).toBe(
      `Bearer ${accessToken}`,
    );
    expect(url.searchParams.get('limit')).toBe('25');

    let items;
    let nextCursor = null;
    if (url.pathname.includes(southId)) {
      expect(term).toBe('mug');
      expect(position).toBeNull();
      await southPending;
      items = [southStock];
    } else {
      expect(url.pathname).toContain(northId);
      if (term !== null) {
        expect(position).toBeNull();
        items = term === 'mug' ? [reservedStock] : [];
        nextCursor = term === 'mug' ? 'north-filtered-cursor' : null;
      } else if (position === cursor) {
        items = [reservedStock];
      } else {
        expect(position).toBeNull();
        items = [neverStocked];
        nextCursor = cursor;
      }
    }
    return route.fulfill({ json: { items, nextCursor } });
  });

  await page.goto(`/inventory?store=${northId}`);
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  const picker = page.getByLabel('Current store');
  const table = page.getByRole('table', { name: 'Inventory balances' });
  await expect(picker).toHaveValue(northId);
  await expect(
    page.getByText('Stock balances for Market North.'),
  ).toBeVisible();
  await expect(
    page.getByText(/Available stock is on hand minus reserved/),
  ).toBeVisible();
  await expect(
    table.getByRole('columnheader', { name: 'On hand (physical)' }),
  ).toBeVisible();
  await expect(
    table.getByRole('row', { name: /Empty bin/ }).getByRole('cell'),
  ).toHaveText(['BIN-00', '0', '0', '0', '0', 'Low stock']);

  await page.getByRole('button', { name: 'Load more balances' }).click();
  const mug = table.getByRole('row', { name: /Insulated mug/ });
  await expect(mug.getByRole('cell')).toHaveText([
    'MUG-01',
    '12',
    '12',
    '0',
    '3',
    'Low stock',
  ]);
  expect(allRequests[1]?.searchParams.get('cursor')).toBe(cursor);
  await expect(page.getByText('2 balances shown')).toBeVisible();

  await page.getByLabel('Search inventory').fill('nonexistent');
  await page.getByRole('button', { name: 'Search', exact: true }).click();
  await expect(
    page.getByText('No inventory balances match your search.'),
  ).toBeVisible();
  await page.getByLabel('Search inventory').fill(' mug ');
  await page.getByLabel('Search inventory').press('Enter');
  await expect(page).toHaveURL(
    new RegExp(`/inventory\\?store=${northId}&search=mug$`),
  );
  await expect(mug).toBeVisible();
  await expect(table.getByRole('row', { name: /Empty bin/ })).toHaveCount(0);
  await expect(
    page.getByRole('button', { name: 'Load more balances' }),
  ).toBeVisible();

  await picker.focus();
  await picker.selectOption(southId);
  await expect(picker).toBeFocused();
  await expect(page.getByText('Loading inventory…')).toBeVisible();
  await expect(mug).toHaveCount(0);
  await expect(
    page.getByText('Stock balances for Market South.'),
  ).toBeVisible();
  releaseSouth();
  await expect(mug.getByRole('cell')).toHaveText([
    'MUG-01',
    '22',
    '2',
    '20',
    '3',
    'Above threshold',
  ]);
  await expect(page).toHaveURL(
    new RegExp(`/inventory\\?store=${southId}&search=mug$`),
  );
  await expect(
    page.getByRole('button', { name: 'Load more balances' }),
  ).toHaveCount(0);
  await expect(
    page
      .getByRole('navigation', { name: 'Workspace' })
      .getByRole('link', { name: 'Overview' }),
  ).toHaveAttribute('href', `/app?store=${southId}`);
});

test('waits for a selected authorized store, and handles empty or denied inventory', async ({
  page,
}) => {
  await provider(page);
  await page.route('**/api/v1/stores?*', (route) =>
    route.fulfill({
      json: {
        items: [
          storeFixture(northId, 'NORTH', 'Market North'),
          storeFixture(southId, 'SOUTH', 'Market South'),
        ],
        nextCursor: null,
      },
    }),
  );
  const requests: string[] = [];
  await page.route('**/api/v1/stores/*/inventory?*', (route) => {
    const path = new URL(route.request().url()).pathname;
    requests.push(path);
    return path.includes(northId)
      ? route.fulfill({ json: { items: [], nextCursor: null } })
      : route.fulfill({
          status: 403,
          contentType: 'application/problem+json',
          body: JSON.stringify({ code: 'forbidden' }),
        });
  });

  await page.goto('/app/inventory');
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  const picker = page.getByLabel('Current store');
  await expect(
    page.getByText('Select a store to view its inventory.'),
  ).toBeVisible();
  expect(requests).toEqual([]);
  await picker.selectOption(northId);
  await expect(
    page.getByText('This store has no recorded inventory balances.'),
  ).toBeVisible();
  await picker.selectOption(southId);
  await expect(page.getByRole('alert')).toContainText(
    'You don’t have access to this inventory.',
  );
  await expect(
    page.getByRole('table', { name: 'Inventory balances' }),
  ).toHaveCount(0);
  expect(requests).toEqual([
    `/api/v1/stores/${northId}/inventory`,
    `/api/v1/stores/${southId}/inventory`,
  ]);
});

test('receives first stock, refreshes a conflicting correction, and uses committed inventory values', async ({
  page,
}) => {
  await provider(page, { admin: true, inventoryStoreId: northId });
  await page.route('**/api/v1/stores?*', (route) =>
    route.fulfill({
      json: {
        items: [
          storeFixture(northId, 'NORTH', 'Market North'),
          storeFixture(southId, 'SOUTH', 'Market South'),
        ],
        nextCursor: null,
      },
    }),
  );
  const product = {
    id: lowProduct,
    sku: 'MUG-01',
    name: 'Insulated mug',
    unitPrice: 2.5,
    currency: 'USD',
    isActive: true,
  };
  await page.route(`**/api/v1/stores/${northId}/products?*`, (route) => {
    const term = new URL(route.request().url()).searchParams.get('search');
    return route.fulfill({
      json: { items: term === 'not here' ? [] : [product], nextCursor: null },
    });
  });

  type QuantitySnapshot = {
    onHand: number;
    reserved: number;
    available: number;
  };
  let stock: QuantitySnapshot = { onHand: 0, reserved: 0, available: 0 };
  let initialized = false;
  let reads = 0;
  let corrections = 0;
  const writes: unknown[] = [];
  const timestamp = '2026-12-15T00:00:00Z';
  function currentInventory() {
    return {
      ...balanceFixture(
        northId,
        product.name,
        product.sku,
        product.id,
        stock.onHand,
        stock.reserved,
        0,
      ),
      reorderThreshold: initialized ? 0 : null,
      updatedAt: initialized ? timestamp : null,
    };
  }
  await page.route('**/api/v1/stores/*/inventory?*', (route) => {
    reads++;
    const north = new URL(route.request().url()).pathname.includes(northId);
    return route.fulfill({
      json: {
        items: north && initialized ? [currentInventory()] : [],
        nextCursor: null,
      },
    });
  });
  await page.route(
    `**/api/v1/stores/${northId}/inventory/${product.id}`,
    (route) => route.fulfill({ json: currentInventory() }),
  );
  let latestMovement: object | undefined;
  await page.route('**/api/v1/inventory/adjustments', (route) => {
    expect(route.request().method()).toBe('POST');
    expect(route.request().headers().authorization).toBe(
      `Bearer ${accessToken}`,
    );
    expect(route.request().headers()['idempotency-key']).toBeUndefined();
    const body = route.request().postDataJSON();
    writes.push(body);
    expect(body.storeId).toBe(northId);
    expect(body.productId).toBe(product.id);

    if (body.reason === 'Uncertain delivery')
      return route.abort('connectionreset');
    if (body.kind === 'correction') {
      const attempt = ++corrections;
      if (attempt === 1)
        return route.fulfill({
          status: 400,
          contentType: 'application/problem+json',
          body: JSON.stringify({
            code: 'validation-failed',
            errors: { reasonCode: ['This reason code was rejected.'] },
          }),
        });
      if (attempt === 2) {
        stock = { onHand: 8, reserved: 2, available: 6 };
        return route.fulfill({
          status: 409,
          contentType: 'application/problem+json',
          body: JSON.stringify({
            code: 'inventory-update-conflict',
            detail: 'The balance changed. Refresh before retrying.',
          }),
        });
      }
    }

    const before = initialized
      ? stock
      : { onHand: 2, reserved: 0, available: 2 };
    stock = {
      onHand: before.onHand + body.quantityDelta,
      reserved: before.reserved,
      available: before.available + body.quantityDelta,
    };
    initialized = true;
    latestMovement = {
      id: '634f8ef4-1f51-4917-95a4-64418c9e82dc',
      storeId: northId,
      productId: product.id,
      sku: product.sku,
      orderId: null,
      kind: body.kind,
      actor: { kind: 'user', userId: '6b1ba994-e470-48e4-ba1b-cc7d122e75ac' },
      occurredAt: timestamp,
      correlationId: '07a90151-7540-474b-a7bb-a77686483945',
      reason: body.reason ?? body.reasonCode,
      reasonCode: body.reasonCode ?? null,
      onHandDelta: body.quantityDelta,
      reservedDelta: 0,
      before,
      after: stock,
    };
    return route.fulfill({ status: 201, json: latestMovement });
  });
  await page.route('**/api/v1/inventory/movements?*', (route) => {
    const params = new URL(route.request().url()).searchParams;
    expect(params.get('storeId')).toBe(northId);
    expect(params.get('productId')).toBe(product.id);
    return route.fulfill({
      json: { items: [latestMovement], nextCursor: null },
    });
  });

  await page.goto(`/inventory?store=${northId}`);
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  const dialog = page.getByRole('dialog', { name: 'Adjust stock' });
  const adjust = page.getByRole('button', { name: 'Adjust stock' });
  const save = dialog.getByRole('button', { name: 'Save adjustment' });
  const projection = dialog.getByRole('table', {
    name: 'Current and projected stock',
  });
  const inventory = page.getByRole('table', { name: 'Inventory balances' });
  async function selectProduct() {
    await dialog
      .getByLabel('Product', { exact: true })
      .selectOption(product.id);
    await dialog.getByRole('button', { name: 'Continue' }).click();
  }

  await expect(
    page.getByText('This store has no recorded inventory balances.'),
  ).toBeVisible();
  await adjust.click();
  await expect(dialog.getByLabel('Search products')).toBeFocused();
  await dialog.getByLabel('Search products').fill('not here');
  await dialog.getByRole('button', { name: 'Search', exact: true }).click();
  await expect(
    dialog.getByText('No catalog products match this search.'),
  ).toBeVisible();
  await dialog.getByLabel('Search products').fill('MUG');
  await dialog.getByRole('button', { name: 'Search', exact: true }).click();
  await selectProduct();
  await expect(
    dialog.getByText('This product has no recorded balance here.', {
      exact: false,
    }),
  ).toBeVisible();
  await save.click();
  await expect(dialog.getByLabel('Adjustment type')).toHaveAttribute(
    'aria-invalid',
    'true',
  );
  await expect(dialog.getByLabel('Adjustment type')).toBeFocused();
  await auditMobile(page);
  expect(writes).toHaveLength(0);

  await dialog.getByLabel('Adjustment type').selectOption('receipt');
  await dialog.getByLabel('Quantity', { exact: true }).fill('10');
  await dialog.getByLabel('Reason', { exact: true }).fill(' Dock delivery ');
  await expect(
    projection.getByRole('row', { name: /On hand/ }).getByRole('cell'),
  ).toHaveText(['0', '10']);
  const initialReads = reads;
  await save.click();
  await expect(dialog).toHaveCount(0);
  await expect(
    page.getByText('Stock receipt saved.', { exact: false }),
  ).toBeVisible();
  await expect(
    inventory.getByRole('row', { name: /Insulated mug/ }).getByRole('cell'),
  ).toHaveText(['MUG-01', '12', '0', '12', '0', 'Above threshold']);
  expect(reads).toBeGreaterThan(initialReads);
  expect(writes[0]).toEqual({
    storeId: northId,
    productId: product.id,
    kind: 'receipt',
    quantityDelta: 10,
    reason: 'Dock delivery',
  });

  await adjust.click();
  await selectProduct();
  await dialog.getByLabel('Adjustment type').selectOption('correction');
  await dialog.getByLabel('Quantity', { exact: true }).fill('-5');
  await dialog.getByLabel('Reason code').fill('COUNT_LOSS');
  await save.click();
  await expect(
    dialog.getByText('This reason code was rejected.'),
  ).toBeVisible();
  await expect(dialog.getByLabel('Reason code')).toBeFocused();
  await expect(dialog.getByLabel('Quantity', { exact: true })).toHaveValue(
    '-5',
  );
  await save.click();
  await expect(dialog.getByRole('alert')).toContainText('The balance changed.');
  await expect(save).toBeDisabled();
  expect(writes).toHaveLength(3);
  await dialog.getByRole('button', { name: 'Refresh balance' }).click();
  await expect(
    dialog.getByText('Balance refreshed.', { exact: false }),
  ).toBeVisible();
  await expect(
    projection.getByRole('row', { name: /Available/ }).getByRole('cell'),
  ).toHaveText(['6', '1']);
  await expect(dialog.getByLabel('Reason code')).toHaveValue('COUNT_LOSS');
  await expect(dialog.getByLabel('Quantity', { exact: true })).toHaveValue(
    '-5',
  );
  expect(writes).toHaveLength(3);

  await dialog.getByLabel('Quantity', { exact: true }).fill('-4');
  await save.click();
  await expect(dialog).toHaveCount(0);
  await expect(
    page.getByText('Stock correction saved.', { exact: false }),
  ).toBeVisible();
  await expect(
    inventory.getByRole('row', { name: /Insulated mug/ }).getByRole('cell'),
  ).toHaveText(['MUG-01', '4', '2', '2', '0', 'Above threshold']);
  expect(writes[3]).toEqual({
    storeId: northId,
    productId: product.id,
    kind: 'correction',
    quantityDelta: -4,
    reasonCode: 'COUNT_LOSS',
  });

  await adjust.click();
  await selectProduct();
  await dialog.getByLabel('Adjustment type').selectOption('receipt');
  await dialog.getByLabel('Quantity', { exact: true }).fill('1');
  await dialog.getByLabel('Reason', { exact: true }).fill('Uncertain delivery');
  await save.click();
  await expect(dialog.getByRole('alert')).toContainText(
    'could not confirm whether this adjustment was saved',
  );
  await expect(save).toBeDisabled();
  await dialog.getByRole('button', { name: 'Review recent movements' }).click();
  await expect(dialog.getByText('Recent movements (UTC)')).toBeVisible();
  await expect(dialog.getByRole('listitem')).toContainText('COUNT_LOSS');
  expect(writes).toHaveLength(5);
  await dialog.getByRole('button', { name: 'Close dialog' }).click();
  await page.getByLabel('Current store').selectOption(southId);
  await expect(
    page.getByText('Stock balances for Market South.'),
  ).toBeVisible();
  await expect(adjust).toHaveCount(0);
});

test('filters movement history by store, product, UTC dates, and type, then pages through matching records', async ({
  page,
}) => {
  await provider(page, { admin: true });
  const product = {
    id: lowProduct,
    sku: 'MUG-01',
    name: 'Insulated mug',
    unitPrice: 2.5,
    currency: 'USD',
    isActive: false,
  };
  const receipt = {
    id: '634f8ef4-1f51-4917-95a4-64418c9e82dc',
    storeId: northId,
    productId: product.id,
    sku: product.sku,
    orderId: null,
    kind: 'receipt',
    actor: { kind: 'user', userId: '6b1ba994-e470-48e4-ba1b-cc7d122e75ac' },
    occurredAt: '2026-12-17T23:59:59.999999Z',
    correlationId: '07a90151-7540-474b-a7bb-a77686483945',
    reason: 'Supplier delivery',
    reasonCode: null,
    onHandDelta: 5,
    reservedDelta: 0,
    before: { onHand: 6, reserved: 1, available: 5 },
    after: { onHand: 11, reserved: 1, available: 10 },
  };
  const older = {
    ...receipt,
    id: '964f8ef4-1f51-4917-95a4-64418c9e82dc',
    reason: 'Earlier delivery',
    occurredAt: '2026-12-17T00:00:00Z',
  };
  const expiry = {
    ...receipt,
    id: '834f8ef4-1f51-4917-95a4-64418c9e82dc',
    kind: 'expire',
    actor: { kind: 'worker', name: 'reservation-expiry' },
    reason: null,
    onHandDelta: 0,
    reservedDelta: -1,
    after: { onHand: 6, reserved: 0, available: 6 },
  };
  await page.route('**/api/v1/stores?*', (route) =>
    route.fulfill({
      json: {
        items: [
          storeFixture(northId, 'NORTH', 'Market North'),
          storeFixture(southId, 'SOUTH', 'Market South', false),
        ],
        nextCursor: null,
      },
    }),
  );
  await page.route(`**/api/v1/stores/${northId}/inventory?*`, (route) =>
    route.fulfill({ json: { items: [], nextCursor: null } }),
  );
  await page.route('**/api/v1/stores/*/products?*', (route) => {
    const search = new URL(route.request().url()).searchParams.get('search');
    return route.fulfill({
      json: { items: search === 'MUG' ? [product] : [], nextCursor: null },
    });
  });
  await page.route(`**/api/v1/stores/*/products/${product.id}`, (route) =>
    route.fulfill({ json: product }),
  );

  const requests: URLSearchParams[] = [];
  const cursor = 'opaque+/=movement';
  await page.route('**/api/v1/inventory/movements?*', (route) => {
    const params = new URL(route.request().url()).searchParams;
    requests.push(params);
    expect(route.request().headers().authorization).toBe(
      `Bearer ${accessToken}`,
    );
    expect(params.get('limit')).toBe('25');
    expect(params.get('sort')).toBe('-occurredAt');
    if (params.get('storeId') === southId) {
      expect(params.has('cursor')).toBe(false);
      return route.fulfill({ json: { items: [], nextCursor: null } });
    }
    expect(params.get('storeId')).toBe(northId);
    if (params.get('kind') === 'receipt') {
      expect(params.get('productId')).toBe(product.id);
      expect(params.get('occurredFrom')).toBe('2026-12-17T00:00:00.000Z');
      expect(params.get('occurredBefore')).toBe('2026-12-18T00:00:00.000Z');
      if (params.has('cursor')) {
        expect(params.get('cursor')).toBe(cursor);
        return route.fulfill({ json: { items: [older], nextCursor: null } });
      }
      return route.fulfill({ json: { items: [receipt], nextCursor: cursor } });
    }
    expect(params.has('cursor')).toBe(false);
    return route.fulfill({
      json: {
        items: params.has('productId') ? [receipt] : [receipt, expiry],
        nextCursor: null,
      },
    });
  });

  await page.goto(`/inventory?store=${northId}`);
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await page
    .getByRole('link', { name: 'Movement history', exact: true })
    .click();
  await expect(page).toHaveURL(
    new RegExp(`/inventory/movements\\?store=${northId}$`),
  );
  await expect(
    page.getByRole('heading', { name: 'Inventory Movement History' }),
  ).toBeFocused();
  const table = page.getByRole('table', { name: 'Inventory movements' });
  await expect(
    table.getByRole('columnheader', { name: 'Timestamp (UTC)' }),
  ).toBeVisible();
  const delivered = table
    .getByRole('row')
    .filter({ hasText: 'Supplier delivery' });
  await expect(delivered).toContainText(receipt.actor.userId);
  await expect(delivered).toContainText('+5');
  await expect(delivered.locator('time')).toHaveAttribute(
    'datetime',
    receipt.occurredAt,
  );
  const expired = table.getByRole('row').filter({ hasText: 'Expiry release' });
  await expect(expired).toContainText('reservation-expiry');
  await expect(expired).toContainText('-1');

  await page.getByRole('button', { name: 'Choose product' }).click();
  const picker = page.getByRole('dialog', { name: 'Filter by product' });
  await picker.getByLabel('Search products').fill('MUG');
  await picker.getByRole('button', { name: 'Search', exact: true }).click();
  await picker.getByLabel('Product', { exact: true }).selectOption(product.id);
  await picker.getByRole('button', { name: 'Apply product filter' }).click();
  await expect(table.getByText('Supplier delivery')).toBeVisible();
  await expect(
    table.getByRole('row').filter({ hasText: 'Expiry release' }),
  ).toHaveCount(0);
  expect(requests.at(-1)?.get('productId')).toBe(product.id);

  await page.getByLabel('From date (UTC)').fill('2026-12-18');
  await page.getByLabel('Through date (UTC)').fill('2026-12-17');
  await page.getByLabel('Movement type').selectOption('receipt');
  const count = requests.length;
  await page
    .getByRole('button', { name: 'Apply filters', exact: true })
    .click();
  await expect(
    page.getByText('Choose an end date on or after the start date.'),
  ).toBeVisible();
  expect(requests).toHaveLength(count);
  await page.getByLabel('From date (UTC)').fill('2026-12-17');
  await page
    .getByRole('button', { name: 'Apply filters', exact: true })
    .click();

  await page.getByRole('button', { name: 'Next page' }).click();
  await expect(page.getByText('Page 2 · 1 movement')).toBeVisible();
  await expect(table.getByText('Earlier delivery')).toBeVisible();
  await expect(table.getByText('Supplier delivery')).toHaveCount(0);
  expect(requests.at(-1)?.get('cursor')).toBe(cursor);
  await page.getByRole('button', { name: 'Previous page' }).click();
  await expect(table.getByText('Supplier delivery')).toBeVisible();

  await page.getByLabel('Store', { exact: true }).selectOption(southId);
  await expect(
    page.getByText('No movements match these filters.'),
  ).toBeVisible();
  expect(requests.at(-1)?.get('productId')).toBe(product.id);
  await page.getByRole('button', { name: 'Clear all filters' }).click();
  await expect(
    page.getByText('No inventory movements have been recorded for this store.'),
  ).toBeVisible();
  expect(requests.at(-1)?.has('occurredFrom')).toBe(false);
  expect(requests.at(-1)?.has('kind')).toBe(false);
  await expect(table).toHaveCount(0);
});

test('limits movement history to stores the signed-in account can audit', async ({
  page,
}) => {
  await provider(page, { inventoryStoreId: northId });
  await page.route('**/api/v1/stores?*', (route) =>
    route.fulfill({
      json: {
        items: [
          storeFixture(northId, 'NORTH', 'Market North'),
          storeFixture(southId, 'SOUTH', 'Market South'),
        ],
        nextCursor: null,
      },
    }),
  );
  const scope: Array<string | null> = [];
  await page.route('**/api/v1/inventory/movements?*', (route) => {
    scope.push(new URL(route.request().url()).searchParams.get('storeId'));
    return route.fulfill({ json: { items: [], nextCursor: null } });
  });

  await page.goto(`/inventory/movements?store=${southId}`);
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(
    page.getByText('Movement history is unavailable for this store.', {
      exact: false,
    }),
  ).toBeVisible();
  expect(scope).toEqual([]);
  const stores = page.getByLabel('Store', { exact: true });
  await expect(stores.getByRole('option')).toHaveText([
    'Select a store',
    'Market North',
  ]);
  await stores.selectOption(northId);
  await expect(
    page.getByText('No inventory movements have been recorded for this store.'),
  ).toBeVisible();
  expect(scope).toEqual([northId]);
});

const orderProducts = [
  {
    id: lowProduct,
    sku: 'MUG-01',
    name: 'Travel mug',
    unitPrice: 2.5,
    currency: 'USD',
    isActive: true,
  },
  {
    id: '38b5224c-6cba-4b17-b828-1b049efe8852',
    sku: 'BOWL-02',
    name: 'Mixing bowl',
    unitPrice: 1.1,
    currency: 'USD',
    isActive: true,
  },
] as const;

async function orderCatalog(page: Page) {
  await page.route('**/api/v1/orders?*', (route) =>
    route.fulfill({ json: { items: [], nextCursor: null } }),
  );
  await page.route('**/api/v1/stores?*', (route) =>
    route.fulfill({
      json: {
        items: [
          storeFixture(northId, 'NORTH', 'Market North'),
          storeFixture(southId, 'SOUTH', 'Market South'),
        ],
        nextCursor: null,
      },
    }),
  );
  await page.route(`**/api/v1/stores/${northId}/products?*`, (route) => {
    const params = new URL(route.request().url()).searchParams;
    expect(params.get('isActive')).toBe('true');
    const term = params.get('search')?.toLowerCase() ?? '';
    return route.fulfill({
      json: {
        items: orderProducts.filter((product) =>
          `${product.sku} ${product.name}`.toLowerCase().includes(term),
        ),
        nextCursor: null,
      },
    });
  });
}

async function addOrderItem(page: Page, item: (typeof orderProducts)[number]) {
  await page.getByRole('button', { name: 'Add product' }).click();
  const picker = page.getByRole('dialog', { name: 'Add a product' });
  await picker.getByLabel('Search products').fill(item.sku);
  await picker.getByRole('button', { name: 'Search', exact: true }).click();
  await expect(
    picker.getByLabel('Product', { exact: true }).getByRole('option'),
  ).toHaveCount(2);
  await picker.getByLabel('Product', { exact: true }).selectOption(item.id);
  await picker.getByRole('button', { name: 'Add to order' }).click();
  await expect(picker).toHaveCount(0);
}

const serverOrder = {
  id: '634f8ef4-1f51-4917-95a4-64418c9e82dc',
  storeId: northId,
  currency: 'USD',
  status: 'reserved',
  createdAt: '2026-12-18T00:00:00Z',
  expiresAt: '2026-12-18T00:15:00Z',
  closedAt: null,
};

test('does not display cached orders from a store removed from the accessible directory', async ({
  page,
}) => {
  await provider(page, { admin: true });
  let hasSouth = true;
  let release!: () => void;
  const pending = new Promise<void>((resolve) => {
    release = resolve;
  });
  await page.route('**/api/v1/stores?*', (route) =>
    route.fulfill({
      json: {
        items: [
          storeFixture(northId, 'NORTH', 'Market North'),
          ...(hasSouth ? [storeFixture(southId, 'SOUTH', 'Market South')] : []),
        ],
        nextCursor: null,
      },
    }),
  );
  await page.route('**/api/v1/orders?*', async (route) => {
    const limit = new URL(route.request().url()).searchParams.get('limit');
    if (limit === '25' && !hasSouth) await pending;
    return route.fulfill({
      json: {
        items:
          limit === '25' && hasSouth
            ? [{ ...serverOrder, storeId: southId, totalAmount: 9.99 }]
            : [],
        nextCursor: null,
      },
    });
  });
  await page.route('**/api/v1/analytics/sales?*', (route) =>
    route.fulfill({ json: { completedSalesUsd: 0, completedOrders: 0 } }),
  );
  await page.route('**/api/v1/analytics/operations?*', (route) =>
    route.fulfill({
      json: { activeReservations: 0, lowStock: [], hasMoreLowStock: false },
    }),
  );
  await page.goto('/orders');
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(
    page.getByRole('table', { name: 'Orders' }).getByText('Market South'),
  ).toBeVisible();
  hasSouth = false;
  const navigation = page.getByRole('navigation', { name: 'Workspace' });
  await navigation.getByRole('link', { name: 'Overview' }).click();
  await page.getByRole('button', { name: 'Refresh', exact: true }).click();
  await expect(
    page.getByText('All stores you can access · 1 store'),
  ).toBeVisible();
  try {
    await navigation.getByRole('link', { name: 'Orders' }).click();
    await expect(page.getByText('Loading orders…')).toBeVisible();
    await expect(page.getByRole('table', { name: 'Orders' })).toHaveCount(0);
  } finally {
    release();
  }
  await expect(
    page.getByText('No orders have been recorded', { exact: false }),
  ).toBeVisible();
});

test('does not allow a cached catalog selection while checking access or after concealment', async ({
  page,
}) => {
  await provider(page, { inventoryStoreId: northId });
  await orderCatalog(page);
  let deny = false;
  let release!: () => void;
  const pending = new Promise<void>((resolve) => {
    release = resolve;
  });
  await page.route(`**/api/v1/stores/${northId}/products?*`, async (route) => {
    if (deny) {
      await pending;
      return route.fulfill({
        status: 404,
        contentType: 'application/problem+json',
        body: JSON.stringify({ code: 'not-found' }),
      });
    }
    return route.fulfill({ json: { items: orderProducts, nextCursor: null } });
  });
  await page.goto(`/orders/new?store=${northId}`);
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  const add = page.getByRole('button', { name: 'Add product' });
  const picker = page.getByRole('dialog', { name: 'Add a product' });
  await add.click();
  await expect(
    picker.getByLabel('Product', { exact: true }).getByRole('option'),
  ).toHaveCount(3);
  await page.keyboard.press('Escape');
  await expect(picker).toBeHidden();
  deny = true;
  try {
    await add.click();
    await picker
      .getByLabel('Product', { exact: true })
      .selectOption(orderProducts[0].id);
    await expect(
      picker.getByRole('button', { name: 'Add to order' }),
    ).toBeDisabled();
  } finally {
    release();
  }
  await expect(picker.getByRole('alert')).toBeVisible();
  await expect(picker.getByLabel('Product', { exact: true })).toHaveCount(0);
  await expect(
    picker.getByRole('button', { name: 'Add to order' }),
  ).toHaveCount(0);
});

test('builds a multi-product order, shows stock conflicts, and uses a fresh key for an edited request', async ({
  page,
}) => {
  await provider(page, { admin: true, inventoryStoreId: northId });
  await orderCatalog(page);
  let stockReads = 0;
  await page.route(`**/api/v1/stores/${northId}/inventory/*`, (route) => {
    stockReads++;
    const from = new URL(route.request().url()).pathname;
    const product = orderProducts.find((item) => from.endsWith(item.id))!;
    return route.fulfill({
      json: balanceFixture(
        northId,
        product.name,
        product.sku,
        product.id,
        4,
        2,
        0,
      ),
    });
  });
  const posts: { key: string; body: unknown }[] = [];
  let releaseFirst!: () => void;
  const firstPending = new Promise<void>((resolve) => {
    releaseFirst = resolve;
  });
  await page.route('**/api/v1/orders', async (route) => {
    const request = route.request();
    expect(request.method()).toBe('POST');
    const key = request.headers()['idempotency-key']!;
    expect(key).toMatch(/^[a-f0-9-]{36}$/);
    posts.push({ key, body: request.postDataJSON() });
    if (posts.length === 1) await firstPending;
    if (posts.length < 3)
      return route.fulfill({
        status: 409,
        contentType: 'application/problem+json',
        body: JSON.stringify({
          code: 'insufficient-stock',
          detail: 'The store cannot reserve the requested quantities.',
        }),
      });
    return route.fulfill({
      status: 201,
      json: {
        ...serverOrder,
        totalAmount: 6.4,
        items: [
          {
            productId: orderProducts[0].id,
            sku: 'MUG-01',
            quantity: 2,
            unitPrice: 2.65,
            lineTotal: 5.3,
          },
          {
            productId: orderProducts[1].id,
            sku: 'BOWL-02',
            quantity: 1,
            unitPrice: 1.1,
            lineTotal: 1.1,
          },
        ],
      },
    });
  });

  await page.goto('/orders');
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await page.getByRole('link', { name: 'Create order' }).click();
  const stores = page.getByLabel('Order store');
  await expect(stores.getByRole('option')).toHaveText([
    'Select a store',
    'Market North',
  ]);
  await stores.selectOption(northId);
  await addOrderItem(page, orderProducts[0]);
  await addOrderItem(page, orderProducts[1]);
  const cart = page.getByRole('table', { name: 'Order items' });
  await expect(cart.getByRole('row', { name: /MUG-01/ })).toContainText(
    '2 available',
  );
  await expect(cart.getByRole('row', { name: /MUG-01/ })).toContainText(
    '$2.50',
  );
  await page.getByRole('button', { name: 'Remove BOWL-02' }).click();
  await expect(cart.getByRole('row', { name: /BOWL-02/ })).toHaveCount(0);
  await expect(
    page.getByRole('heading', { name: 'Order items' }),
  ).toBeFocused();
  await expect(
    page.getByRole('status').filter({ hasText: 'BOWL-02 removed.' }),
  ).toBeVisible();
  await addOrderItem(page, orderProducts[1]);

  const mug = page.getByLabel('Quantity for MUG-01');
  const submit = page.getByRole('button', { name: 'Reserve order' });
  await mug.fill('1.5');
  await submit.click();
  await expect(mug).toHaveAttribute('aria-invalid', 'true');
  await auditMobile(page);
  expect(posts).toHaveLength(0);
  await mug.fill('3');
  await expect(
    page.getByText('Requested quantity exceeds this stock check.'),
  ).toBeVisible();
  const readsBefore = stockReads;
  await submit.evaluate((button: HTMLButtonElement) => {
    button.click();
    button.click();
  });
  await expect(
    page.getByRole('button', { name: 'Submitting…' }),
  ).toBeDisabled();
  await expect.poll(() => posts.length).toBe(1);
  releaseFirst();
  await expect(page.getByRole('alert')).toContainText('Stock conflict.');
  await expect(mug).toHaveValue('3');
  await expect.poll(() => stockReads).toBeGreaterThan(readsBefore);

  await submit.click();
  await expect.poll(() => posts.length).toBe(2);
  await expect(page.getByRole('alert')).toContainText('Stock conflict.');
  expect(posts[1]).toEqual(posts[0]);
  await mug.fill('2');
  await expect(page.getByText('$6.10')).toBeVisible();
  await submit.click();
  await expect(
    page.getByRole('heading', { name: 'Order recorded' }),
  ).toBeVisible();
  await expect(page.getByText('$6.40')).toBeVisible();
  expect(posts).toHaveLength(3);
  expect(posts[2]?.key).not.toBe(posts[1]?.key);
  expect(posts[2]?.body).toEqual({
    storeId: northId,
    items: [
      { productId: orderProducts[1].id, quantity: 1 },
      { productId: orderProducts[0].id, quantity: 2 },
    ],
  });
});

test('recovers an interrupted order after reload with the same key and payload', async ({
  page,
}) => {
  await provider(page, { inventoryStoreId: northId });
  await orderCatalog(page);
  const product = orderProducts[0];
  await page.route(
    `**/api/v1/stores/${northId}/inventory/${product.id}`,
    (route) =>
      route.fulfill({
        json: balanceFixture(
          northId,
          product.name,
          product.sku,
          product.id,
          10,
          0,
          0,
        ),
      }),
  );
  const attempts: { key: string; body: string | null }[] = [];
  await page.route('**/api/v1/orders', (route) => {
    attempts.push({
      key: route.request().headers()['idempotency-key']!,
      body: route.request().postData(),
    });
    if (attempts.length === 1) return route.abort('connectionreset');
    return route.fulfill({
      status: 200,
      headers: { 'Idempotency-Replayed': 'true' },
      json: {
        ...serverOrder,
        totalAmount: 2.5,
        items: [
          {
            productId: product.id,
            sku: product.sku,
            quantity: 1,
            unitPrice: 2.5,
            lineTotal: 2.5,
          },
        ],
      },
    });
  });
  await page.goto(`/orders/new?store=${northId}`);
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await addOrderItem(page, product);
  await page.getByRole('button', { name: 'Reserve order' }).click();
  await expect(page.getByRole('alert')).toContainText(
    'could not confirm the order result',
  );
  expect(attempts).toHaveLength(1);
  await expect(page.getByLabel('Quantity for MUG-01')).toHaveAttribute(
    'readonly',
    '',
  );
  await page.reload();
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(page.getByLabel('Order store')).toBeDisabled();
  await expect(page.getByLabel('Quantity for MUG-01')).toHaveValue('1');
  expect(attempts).toHaveLength(1);

  await page.getByRole('button', { name: 'Retry same submission' }).click();
  await expect(
    page.getByRole('heading', { name: 'Order recorded' }),
  ).toBeVisible();
  await expect(page.getByText(serverOrder.id)).toBeVisible();
  expect(attempts).toHaveLength(2);
  expect(attempts[1]).toEqual(attempts[0]);
  await page.getByRole('button', { name: 'Create another order' }).click();
  await expect(
    page.getByText('Add a product to start the order.'),
  ).toBeVisible();
});

test('lists live orders with store, status, and UTC date filters, then opens details', async ({
  page,
}) => {
  await provider(page, { admin: true });
  const reserved = {
    id: 'c8a7c768-817d-4a48-8e32-7974549e2001',
    storeId: northId,
    status: 'reserved',
    createdAt: '2026-12-17T15:10:05Z',
    expiresAt: '2026-12-17T15:25:05Z',
    closedAt: null,
    totalAmount: 12.34,
    currency: 'USD',
  };
  const confirmed = {
    ...reserved,
    id: 'a44dcdf4-574a-4ccc-9a57-93da3dbcbed5',
    status: 'confirmed',
    totalAmount: 9.99,
  };
  const cancelled = {
    ...reserved,
    id: 'c3edcdf4-574a-4ccc-9a57-93da3dbcbed5',
    status: 'cancelled',
    totalAmount: 0,
  };
  const expired = {
    ...reserved,
    id: '82faadf4-574a-4ccc-9a57-93da3dbcbed5',
    status: 'expired',
    totalAmount: 2.3,
  };
  const older = {
    ...reserved,
    id: '9681cdf4-574a-4ccc-9a57-93da3dbcbed5',
    createdAt: '2026-12-17T01:00:00Z',
    totalAmount: 5.67,
  };
  await page.route('**/api/v1/stores?*', (route) =>
    route.fulfill({
      json: {
        items: [
          storeFixture(northId, 'NORTH', 'Market North'),
          storeFixture(southId, 'SOUTH', 'Market South'),
        ],
        nextCursor: null,
      },
    }),
  );
  const requests: URLSearchParams[] = [];
  const cursor = 'opaque+/=order';
  await page.route('**/api/v1/orders?*', (route) => {
    const params = new URL(route.request().url()).searchParams;
    requests.push(params);
    expect(route.request().headers().authorization).toBe(
      `Bearer ${accessToken}`,
    );
    expect(params.get('limit')).toBe('25');
    expect(params.get('sort')).toBe('-createdAt');
    if (params.get('storeId') === southId)
      return route.fulfill({ json: { items: [], nextCursor: null } });
    if (params.get('status') === 'reserved') {
      expect(params.get('storeId')).toBe(northId);
      expect(params.get('createdFrom')).toBe('2026-12-17T00:00:00.000Z');
      expect(params.get('createdBefore')).toBe('2026-12-18T00:00:00.000Z');
      if (params.has('cursor')) {
        expect(params.get('cursor')).toBe(cursor);
        return route.fulfill({ json: { items: [older], nextCursor: null } });
      }
      return route.fulfill({ json: { items: [reserved], nextCursor: cursor } });
    }
    expect(params.has('cursor')).toBe(false);
    return route.fulfill({
      json: {
        items: [reserved, confirmed, cancelled, expired],
        nextCursor: null,
      },
    });
  });
  await page.route(`**/api/v1/orders/${reserved.id}`, (route) =>
    route.fulfill({
      json: {
        ...reserved,
        items: [
          {
            productId: lowProduct,
            sku: 'MUG-01',
            quantity: 2,
            unitPrice: 6.17,
            lineTotal: 12.34,
          },
        ],
      },
    }),
  );
  await page.route(`**/api/v1/orders/${reserved.id}/events`, (route) =>
    route.fulfill({ json: { orderId: reserved.id, events: [] } }),
  );
  await page.route(`**/api/v1/stores/${northId}`, (route) =>
    route.fulfill({ json: storeFixture(northId, 'NORTH', 'Market North') }),
  );

  await page.goto('/orders');
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  const table = page.getByRole('table', { name: 'Orders', exact: true });
  await expect(table.getByRole('row')).toHaveCount(5);
  await expect(table.getByText('Reserved', { exact: true })).toHaveAttribute(
    'data-tone',
    'warning',
  );
  await expect(table.getByText('Confirmed', { exact: true })).toHaveAttribute(
    'data-tone',
    'success',
  );
  await expect(table.getByText('Cancelled', { exact: true })).toHaveAttribute(
    'data-tone',
    'danger',
  );
  await expect(table.getByText('Expired', { exact: true })).toHaveAttribute(
    'data-tone',
    'neutral',
  );
  await expect(table.getByText('$12.34', { exact: true })).toBeVisible();
  await expect(table.getByText('$0.00', { exact: true })).toBeVisible();
  await expect(
    table.locator(`time[datetime="${reserved.createdAt}"]`).first(),
  ).toBeVisible();
  await expect(table.getByText('Market North').first()).toBeVisible();

  await page.getByLabel('Current store').selectOption(northId);
  await page.getByLabel('Order status').selectOption('reserved');
  await page.getByLabel('Created from (UTC)').fill('2026-12-18');
  await page.getByLabel('Created through (UTC)').fill('2026-12-17');
  await page.getByRole('button', { name: 'Apply filters' }).click();
  await expect(
    page.getByText('Choose an end date on or after the start date.'),
  ).toBeVisible();
  await page.getByLabel('Created from (UTC)').fill('2026-12-17');
  await page.getByRole('button', { name: 'Apply filters' }).click();
  await expect(
    page.getByRole('heading', { name: 'Order history' }),
  ).toBeFocused();
  await page.getByRole('button', { name: 'Next page' }).click();
  await expect(table.getByText('$5.67')).toBeVisible();
  await expect(page.getByText('Page 2 · 1 order')).toBeVisible();
  expect(requests.at(-1)?.get('cursor')).toBe(cursor);
  await page.getByRole('button', { name: 'Previous page' }).click();
  await expect(table.getByText('$12.34')).toBeVisible();

  await table.getByRole('link', { name: `View order ${reserved.id}` }).click();
  await expect(
    page.getByRole('heading', { name: 'Order details' }),
  ).toBeVisible();
  const items = page.getByRole('table', { name: 'Order items' });
  await expect(
    items.getByRole('row', { name: /MUG-01/ }).getByRole('cell'),
  ).toHaveText(['2', '$6.17', '$12.34']);
  await expect(page.getByText('Reserved', { exact: true })).toHaveAttribute(
    'data-tone',
    'warning',
  );
  await expect(
    page.getByText('No order events have been recorded.'),
  ).toBeVisible();
  await expect(page.getByRole('button', { name: 'Confirm order' })).toHaveCount(
    0,
  );
  await expect(page.getByRole('button', { name: 'Cancel order' })).toHaveCount(
    0,
  );
  await page.getByRole('link', { name: 'Back to Orders' }).click();
  await expect(page.getByLabel('Order status')).toHaveValue('reserved');
  await expect(page.getByLabel('Created from (UTC)')).toHaveValue('2026-12-17');
  await expect(page.getByLabel('Current store')).toHaveValue(northId);
  await page.getByLabel('Current store').selectOption(southId);
  await expect(page.getByText('No orders match these filters.')).toBeVisible();
  expect(requests.at(-1)?.has('cursor')).toBe(false);
});

test('shows order permission errors without exposing rows or hidden detail data', async ({
  page,
}) => {
  await provider(page);
  await page.route('**/api/v1/stores?*', (route) =>
    route.fulfill({
      json: {
        items: [storeFixture(northId, 'NORTH', 'Market North')],
        nextCursor: null,
      },
    }),
  );
  await page.route('**/api/v1/orders?*', (route) =>
    route.fulfill({
      status: 403,
      contentType: 'application/problem+json',
      body: JSON.stringify({ code: 'forbidden' }),
    }),
  );
  await page.goto(`/orders?store=${northId}`);
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(page.getByRole('alert')).toContainText(
    'You don’t have permission to view orders in this scope.',
  );
  await expect(
    page.getByRole('table', { name: 'Orders', exact: true }),
  ).toHaveCount(0);

  const unavailableId = '537402d0-4c4a-4fd7-a8ff-81a8fc6c4fc1';
  await page.route(`**/api/v1/orders/${unavailableId}`, (route) =>
    route.fulfill({ status: 404 }),
  );
  await page.goto(`/orders/${unavailableId}`);
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(page.getByRole('alert')).toContainText(
    'This order could not be found or is outside your store access.',
  );
  await expect(page.getByRole('table', { name: 'Order items' })).toHaveCount(0);
});

for (const action of ['confirm', 'cancel'] as const) {
  test(`loads a direct order link and records a ${action} with refreshed event history`, async ({
    page,
  }) => {
    await provider(page, { inventoryStoreId: northId });
    const id = serverOrder.id;
    const createdAt = new Date(Date.now() - 60_000).toISOString();
    const expiresAt = new Date(Date.now() + 14 * 60_000).toISOString();
    const actor = {
      kind: 'user',
      userId: '6b1ba994-e470-48e4-ba1b-cc7d122e75ac',
      processName: null,
    };
    const first = {
      sequence: 1,
      eventType: 'order.reserved',
      occurredAt: createdAt,
      actor,
      correlationId: null,
    };
    const terminal = action === 'confirm' ? 'confirmed' : 'cancelled';
    let current = {
      ...serverOrder,
      createdAt,
      expiresAt,
      closedAt: null as string | null,
      totalAmount: 19.98,
      items: [
        {
          productId: lowProduct,
          sku: 'MUG-01',
          quantity: 2,
          unitPrice: 9.99,
          lineTotal: 19.98,
        },
      ],
    };
    let events = [first];
    let writes = 0;
    await page.route('**/api/v1/stores?*', (route) =>
      route.fulfill({
        json: {
          items: [storeFixture(northId, 'NORTH', 'Market North')],
          nextCursor: null,
        },
      }),
    );
    await page.route(`**/api/v1/stores/${northId}/inventory?*`, (route) =>
      route.fulfill({
        json: {
          items: [
            balanceFixture(
              northId,
              'Travel mug',
              'MUG-01',
              lowProduct,
              current.status === 'confirmed' ? 8 : 10,
              current.status === 'reserved' ? 2 : 0,
              0,
            ),
          ],
          nextCursor: null,
        },
      }),
    );
    await page.route(`**/api/v1/stores/${northId}`, (route) =>
      route.fulfill({ json: storeFixture(northId, 'NORTH', 'Market North') }),
    );
    await page.route(`**/api/v1/orders/${id}`, (route) =>
      route.fulfill({ json: current }),
    );
    let releaseHistory!: () => void;
    const pendingHistory = new Promise<void>((resolve) => {
      releaseHistory = resolve;
    });
    let historyReads = 0;
    await page.route(`**/api/v1/orders/${id}/events`, async (route) => {
      historyReads++;
      if (action === 'cancel' && historyReads === 1) {
        await pendingHistory;
        await route.abort().catch(() => {});
        return;
      }
      return route.fulfill({ json: { orderId: id, events } });
    });
    let releaseWrite!: () => void;
    const pendingWrite = new Promise<void>((resolve) => {
      releaseWrite = resolve;
    });
    await page.route(`**/api/v1/orders/${id}/${action}`, async (route) => {
      expect(route.request().method()).toBe('POST');
      expect(route.request().postData()).toBeNull();
      expect(route.request().headers().authorization).toBe(
        `Bearer ${accessToken}`,
      );
      writes++;
      await pendingWrite;
      const closedAt = new Date().toISOString();
      current = { ...current, status: terminal, closedAt };
      events = [
        ...events,
        {
          sequence: 2,
          eventType: `order.${terminal}`,
          occurredAt: closedAt,
          actor,
          correlationId: null,
        },
      ];
      return route.fulfill({ json: current });
    });

    const directId = action === 'confirm' ? id.toUpperCase() : id;
    await page.goto(`/orders/${directId}`);
    await page.getByRole('button', { name: 'Continue to sign in' }).click();
    await expect(page).toHaveURL(new RegExp(`/orders/${directId}$`));
    const summary = page.getByRole('region', { name: 'Order summary' });
    const history = page.getByRole('region', { name: 'Event history' });
    await expect(summary.getByText('Market North · NORTH')).toBeVisible();
    await expect(summary.getByText(id, { exact: true })).toBeVisible();
    await expect(
      summary.locator(`time[datetime="${expiresAt}"]`),
    ).toBeVisible();
    await expect(
      summary.locator('dd').filter({ hasText: '$19.98' }),
    ).toBeVisible();
    await expect(
      page.getByRole('table', { name: 'Order items' }).getByText('$9.99'),
    ).toBeVisible();
    if (action === 'confirm') {
      await expect(history.getByText('Stock reserved')).toBeVisible();
      await expect(
        history.getByText(actor.userId, { exact: false }),
      ).toBeVisible();
    } else {
      await expect(history.getByText('Loading order events…')).toBeVisible();
      await expect.poll(() => historyReads).toBe(1);
    }
    await expect(
      summary.getByRole('button', { name: 'Confirm order' }),
    ).toBeVisible();
    await expect(
      summary.getByRole('button', { name: 'Cancel order' }),
    ).toBeVisible();
    if (action === 'confirm') await auditMobile(page);
    const label = action === 'confirm' ? 'Confirm order' : 'Cancel order';
    await summary.getByRole('button', { name: label }).click();
    const dialog = page.getByRole('dialog', { name: label });
    await expect(
      dialog.getByRole('button', { name: 'Keep order as is' }),
    ).toBeFocused();
    if (action === 'confirm') await auditMobile(page, 375);
    await dialog.getByRole('button', { name: 'Keep order as is' }).click();
    await expect(dialog).toHaveCount(0);
    expect(writes).toBe(0);

    await summary.getByRole('button', { name: label }).click();
    await dialog
      .getByRole('button', { name: label })
      .evaluate((button: HTMLButtonElement) => {
        button.click();
        button.click();
      });
    await expect(
      dialog.getByRole('button', { name: 'Saving…' }),
    ).toBeDisabled();
    await page.keyboard.press('Escape');
    await expect(dialog).toBeVisible();
    await expect.poll(() => writes).toBe(1);
    releaseWrite();
    await expect(dialog).toHaveCount(0);
    await expect(
      page.getByRole('region', { name: 'Notifications', exact: true }),
    ).toContainText(`Order ${terminal}.`);
    try {
      await expect(history.getByRole('listitem')).toHaveCount(2);
    } finally {
      releaseHistory();
    }
    await expect(history.getByRole('listitem').last()).toContainText(
      `Order ${terminal}`,
    );
    await expect(
      summary.getByRole('button', { name: 'Confirm order' }),
    ).toHaveCount(0);
    await expect(
      summary.getByRole('button', { name: 'Cancel order' }),
    ).toHaveCount(0);
    expect(writes).toBe(1);
    await page
      .getByRole('navigation', { name: 'Workspace' })
      .getByRole('link', { name: 'Inventory', exact: true })
      .click();
    await page.getByLabel('Current store').selectOption(northId);
    const balance = page
      .getByRole('table', { name: 'Inventory balances' })
      .getByRole('row', { name: /Travel mug/ });
    const onHand = action === 'confirm' ? '8' : '10';
    await expect(balance.getByRole('cell')).toHaveText([
      'MUG-01',
      onHand,
      '0',
      onHand,
      '0',
      'Above threshold',
    ]);
  });
}

const actionConflicts = [
  {
    name: 'another user confirms the order',
    command: 'Cancel order',
    status: 'confirmed',
    statusLabel: 'Confirmed',
    code: 'order-state-conflict',
    expected: 'The order was already confirmed.',
  },
  {
    name: 'another user cancels the order',
    command: 'Confirm order',
    status: 'cancelled',
    statusLabel: 'Cancelled',
    code: 'order-state-conflict',
    expected: 'The order was already cancelled.',
  },
  {
    name: 'the expiration worker releases the order',
    command: 'Cancel order',
    status: 'expired',
    statusLabel: 'Expired',
    code: 'order-state-conflict',
    expected: 'The reservation has expired.',
  },
  {
    name: 'the database deadline passes before expiration is recorded',
    command: 'Cancel order',
    status: 'reserved',
    statusLabel: 'Reserved',
    code: 'order-expiry-reached',
    expected:
      'The reservation deadline has passed. Expiration has yet to be recorded.',
  },
] as const;

for (const {
  name,
  command,
  status,
  statusLabel,
  code,
  expected,
} of actionConflicts) {
  test(`refreshes stale order and inventory data when ${name}`, async ({
    page,
  }) => {
    await provider(page, { inventoryStoreId: northId });
    const id = serverOrder.id;
    const timestamp = new Date(Date.now() - 60_000).toISOString();
    const deadline = new Date(Date.now() + 14 * 60_000).toISOString();
    const otherUser = '42d81177-b0cf-41c6-8d17-16b0d1623bc3';
    let changed = false;
    let reads = 0;
    let historyReads = 0;
    let writes = 0;

    await page.route('**/api/v1/stores?*', (route) =>
      route.fulfill({
        json: {
          items: [storeFixture(northId, 'NORTH', 'Market North')],
          nextCursor: null,
        },
      }),
    );
    await page.route(`**/api/v1/stores/${northId}`, (route) =>
      route.fulfill({ json: storeFixture(northId, 'NORTH', 'Market North') }),
    );
    await page.route(`**/api/v1/stores/${northId}/inventory?*`, (route) =>
      route.fulfill({
        json: {
          items: [
            balanceFixture(
              northId,
              'Travel mug',
              'MUG-01',
              lowProduct,
              changed && status === 'confirmed' ? 8 : 10,
              changed && status !== 'reserved' ? 0 : 2,
              0,
            ),
          ],
          nextCursor: null,
        },
      }),
    );
    await page.route(`**/api/v1/orders/${id}`, (route) => {
      reads++;
      return route.fulfill({
        json: {
          ...serverOrder,
          createdAt: timestamp,
          expiresAt: deadline,
          closedAt: changed && status !== 'reserved' ? deadline : null,
          status: changed ? status : 'reserved',
          totalAmount: 0,
          items: [],
        },
      });
    });
    await page.route(`**/api/v1/orders/${id}/events`, (route) => {
      historyReads++;
      const events: object[] = [
        {
          sequence: 1,
          eventType: 'order.reserved',
          occurredAt: timestamp,
          actor: { kind: 'user', userId: otherUser, processName: null },
          correlationId: null,
        },
      ];
      if (changed && status !== 'reserved') {
        events.push({
          sequence: 2,
          eventType: `order.${status}`,
          occurredAt: deadline,
          actor:
            status === 'expired'
              ? {
                  kind: 'worker',
                  userId: null,
                  processName: 'reservation-expiry',
                }
              : { kind: 'user', userId: otherUser, processName: null },
          correlationId: null,
        });
      }
      return route.fulfill({ json: { orderId: id, events } });
    });
    const endpoint = command === 'Cancel order' ? 'cancel' : 'confirm';
    await page.route(`**/api/v1/orders/${id}/${endpoint}`, (route) => {
      changed = true;
      writes++;
      return route.fulfill({
        status: 409,
        contentType: 'application/problem+json',
        body: JSON.stringify({
          code,
          detail:
            code === 'order-state-conflict'
              ? 'Only a reserved order can be changed.'
              : "The order's reservation deadline has passed.",
        }),
      });
    });

    await page.goto(`/orders/${id}?store=${northId}`);
    await page.getByRole('button', { name: 'Continue to sign in' }).click();
    const summary = page.getByRole('region', { name: 'Order summary' });
    const history = page.getByRole('region', { name: 'Event history' });
    await expect(history.getByText('Stock reserved')).toBeVisible();
    await summary.getByRole('button', { name: command }).click();
    await page
      .getByRole('dialog', { name: command })
      .getByRole('button', { name: command })
      .click();
    await expect(summary.getByRole('alert')).toContainText(expected);
    await expect(summary.getByText(statusLabel, { exact: true })).toBeVisible();
    await expect(
      summary.getByRole('button', { name: 'Confirm order' }),
    ).toHaveCount(0);
    await expect(
      summary.getByRole('button', { name: 'Cancel order' }),
    ).toHaveCount(0);
    await expect(history.getByRole('listitem')).toHaveCount(
      status === 'reserved' ? 1 : 2,
    );
    if (status === 'expired') {
      await expect(history.getByRole('listitem').last()).toContainText(
        'Process reservation-expiry',
      );
    } else if (status !== 'reserved') {
      await expect(history.getByRole('listitem').last()).toContainText(
        `User ID ${otherUser}`,
      );
    }
    expect(reads).toBeGreaterThanOrEqual(2);
    await expect.poll(() => historyReads).toBeGreaterThanOrEqual(2);
    expect(writes).toBe(1);

    await page
      .getByRole('navigation', { name: 'Workspace' })
      .getByRole('link', { name: 'Inventory', exact: true })
      .click();
    const balance = page
      .getByRole('table', { name: 'Inventory balances' })
      .getByRole('row', { name: /Travel mug/ });
    await expect(balance.getByRole('cell')).toHaveText([
      'MUG-01',
      status === 'confirmed' ? '8' : '10',
      status === 'reserved' ? '2' : '0',
      status === 'expired' || status === 'cancelled' ? '10' : '8',
      '0',
      'Above threshold',
    ]);
  });
}

test('charts live analytics with exact USD values, date and store filters, and current low stock', async ({
  page,
}) => {
  await provider(page, { admin: true });
  await page.route('**/api/v1/stores?*', (route) =>
    route.fulfill({
      json: {
        items: [
          storeFixture(northId, 'NORTH', 'Market North'),
          storeFixture(southId, 'SOUTH', 'Market South'),
        ],
        nextCursor: null,
      },
    }),
  );
  const requests: { name: string; params: URLSearchParams }[] = [];
  let stockReads = 0;
  const balance = balanceFixture(
    northId,
    'Travel mug',
    'MUG-01',
    lowProduct,
    8,
    7,
    2,
  );
  let releaseSales!: () => void;
  const pending = new Promise<void>((resolve) => {
    releaseSales = resolve;
  });
  await page.route('**/api/v1/analytics/*?*', async (route) => {
    const url = new URL(route.request().url());
    const name = url.pathname.split('/').at(-1)!;
    const params = url.searchParams;
    requests.push({ name, params });
    expect(route.request().headers().authorization).toBe(
      `Bearer ${accessToken}`,
    );
    if (name === 'operations') {
      stockReads++;
      expect(params.has('from')).toBe(false);
      expect(params.get('storeIds')?.split(',').sort()).toEqual(
        [northId, southId].sort(),
      );
      return route.fulfill({
        json: {
          activeReservations: 1,
          lowStock: [balance],
          hasMoreLowStock: true,
        },
      });
    }
    const zip = params.get('storeIds')?.split(',').sort();
    expect(zip).toEqual(
      zip?.length === 1 ? [northId] : [northId, southId].sort(),
    );
    const start = params.get('from')!.slice(0, 10);
    if (name === 'daily-sales') {
      expect(params.get('includeEmpty')).toBe('true');
      await pending;
      return route.fulfill({
        contentType: 'application/json',
        body: JSON.stringify([
          { date: start, completedOrders: 1, completedSalesUsd: 2 },
        ]).replace(
          '"completedSalesUsd":2',
          '"completedSalesUsd":9999999999990000.01',
        ),
      });
    }
    if (name === 'daily-orders') {
      expect(params.get('includeEmpty')).toBe('true');
      return route.fulfill({
        json: [
          { date: start, reserved: 1, confirmed: 2, cancelled: 3, expired: 4 },
        ],
      });
    }
    expect(name).toBe('top-products');
    expect(params.get('limit')).toBe('10');
    return route.fulfill({
      json: [
        {
          productId: lowProduct,
          sku: 'MUG-01',
          name: 'Travel mug',
          unitsSold: 2,
          completedSalesUsd: 19.98,
        },
      ],
    });
  });
  await page.route('**/api/v1/inventory/low-stock?*', (route) => {
    const params = new URL(route.request().url()).searchParams;
    expect(params.get('storeId')).toBe(northId);
    expect(params.has('from')).toBe(false);
    return route.fulfill({ json: { items: [balance], nextCursor: null } });
  });

  await page.goto('/app/analytics?from=2026-12-15&through=2026-12-17');
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(page.getByText('Loading confirmed sales…')).toBeVisible();
  await expect(
    page.getByRole('table', { name: 'Low-stock balances' }),
  ).toContainText('Travel mug');
  await expect(
    page.getByText('Showing the six most urgent balances.', { exact: false }),
  ).toBeVisible();
  releaseSales();

  const sales = page.getByRole('region', {
    name: 'Confirmed sales',
    exact: true,
  });
  await expect(
    sales
      .getByRole('definition')
      .filter({ hasText: '$9,999,999,999,990,000.01' }),
  ).toBeVisible();
  await expect(
    sales.getByRole('img', { name: /Confirmed sales in USD by UTC/ }),
  ).toBeVisible();
  await expect(sales.getByText(/Loaded.*UTC/)).toBeVisible();
  await sales.getByText('View confirmed sales data').click();
  await expect(
    sales
      .getByRole('table')
      .getByRole('cell', { name: '$9,999,999,999,990,000.01' }),
  ).toBeVisible();
  const daily = page.getByRole('region', { name: 'Daily orders' });
  await expect(
    daily.getByRole('img', { name: /UTC creation date/ }),
  ).toBeVisible();
  await daily.getByText('View daily order data').click();
  await expect(
    daily
      .getByRole('table')
      .getByRole('row', { name: /Dec 15/ })
      .getByRole('cell'),
  ).toHaveText(['1', '2', '3', '4']);
  await expect(
    page.getByRole('table', { name: 'Top products by units sold' }),
  ).toContainText('$19.98');
  await auditMobile(page);
  expect(
    requests.find((item) => item.name === 'daily-sales')?.params.get('to'),
  ).toBe('2026-12-18');
  expect(
    requests.find((item) => item.name === 'top-products')?.params.get('to'),
  ).toBe('2026-12-18T00:00:00.000Z');

  await page.getByLabel('From date (UTC)').fill('2026-12-16');
  await page.getByRole('button', { name: 'Apply dates' }).click();
  await expect
    .poll(() =>
      requests
        .filter((item) => item.name === 'daily-sales')
        .at(-1)
        ?.params.get('from'),
    )
    .toBe('2026-12-16');
  expect(stockReads).toBe(1);
  await page.getByLabel('Current store').selectOption(northId);
  await expect
    .poll(() =>
      requests
        .filter((item) => item.name === 'top-products')
        .at(-1)
        ?.params.get('storeIds'),
    )
    .toBe(northId);
  await expect(
    page
      .getByRole('table', { name: 'Low-stock balances' })
      .getByRole('row', { name: /Travel mug/ })
      .getByRole('cell'),
  ).toHaveText(['MUG-01', '8', '7', '1', '2']);
});

test('keeps analytics empty states separate from errors and retries a single panel', async ({
  page,
}) => {
  await provider(page, { inventoryStoreId: northId });
  await page.route('**/api/v1/stores?*', (route) =>
    route.fulfill({
      json: {
        items: [storeFixture(northId, 'NORTH', 'Market North')],
        nextCursor: null,
      },
    }),
  );
  let ready = false;
  await page.route('**/api/v1/analytics/daily-sales?*', (route) =>
    route.fulfill({
      json: [{ date: '2026-12-17', completedOrders: 0, completedSalesUsd: 0 }],
    }),
  );
  await page.route('**/api/v1/analytics/daily-orders?*', (route) =>
    route.fulfill({
      json: [
        {
          date: '2026-12-17',
          reserved: 0,
          confirmed: 0,
          cancelled: 0,
          expired: 0,
        },
      ],
    }),
  );
  await page.route('**/api/v1/analytics/top-products?*', (route) =>
    ready ? route.fulfill({ json: [] }) : route.fulfill({ status: 503 }),
  );
  await page.route('**/api/v1/inventory/low-stock?*', (route) =>
    route.fulfill({ json: { items: [], nextCursor: null } }),
  );
  await page.goto(
    `/analytics?store=${northId}&from=2026-12-17&through=2026-12-17`,
  );
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(
    page.getByText('No sales were confirmed in this period.'),
  ).toBeVisible();
  await expect(
    page.getByText('No orders were created in this period.'),
  ).toBeVisible();
  await expect(
    page.getByText('No products are at or below their reorder threshold.'),
  ).toBeVisible();
  await expect(page.getByRole('alert')).toContainText(
    'Could not load top products.',
  );
  ready = true;
  await page.getByRole('button', { name: 'Retry top products' }).click();
  await expect(
    page.getByText('No product sales were confirmed in this period.'),
  ).toBeVisible();
});

test('public browsing survives failed discovery without calling protected APIs', async ({
  page,
}) => {
  const business: string[] = [];
  let discovery = 0;
  await page.route('**/api/v1/**', (route) => {
    business.push(new URL(route.request().url()).pathname);
    return route.abort();
  });
  await page.route(issuer + '**', (route) => {
    discovery++;
    return route.abort();
  });
  for (const path of [
    '/',
    '/features',
    '/demo',
    '/architecture',
    '/register',
    '/login',
  ]) {
    await page.goto(path);
    await expect(page).toHaveURL(origin + path);
    await expect(page.getByRole('heading', { level: 1 })).toBeVisible();
    await expect(
      page.getByRole('navigation', { name: 'Workspace' }),
    ).toHaveCount(0);
  }
  expect(discovery).toBe(0);
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(page.getByRole('alert')).toContainText('couldn’t reach');
  expect(discovery).toBeGreaterThan(0);
  const afterFailure = discovery;
  await page
    .getByRole('navigation', { name: 'Main' })
    .getByRole('link', { name: 'Live Demo' })
    .click();
  await expect(page.getByText('Demo Environment')).toBeVisible();
  for (const tab of [
    'Stores',
    'Products',
    'Inventory',
    'Orders',
    'Analytics',
  ]) {
    await page
      .getByRole('navigation', { name: 'Demo pages' })
      .getByRole('link', { name: tab })
      .click();
    await expect(page).toHaveURL(origin + '/demo/' + tab.toLowerCase());
    await expect(page.getByRole('heading', { level: 1 })).toBeVisible();
  }
  expect(discovery).toBe(afterFailure);
  expect(business).toEqual([]);
});

test('every protected entry requires login before business requests', async ({
  page,
}) => {
  const business: string[] = [];
  await page.route('**/api/v1/**', (route) => {
    business.push(route.request().method());
    return route.abort();
  });
  for (const path of [
    '/app',
    '/app/stores',
    '/app/products',
    '/app/inventory',
    '/app/orders',
    '/app/analytics',
    '/app/settings',
    '/app/orders/new',
    '/app/inventory/movements',
    '/app/stores/' + northId,
    '/app/orders/' + northId,
  ]) {
    await page.goto(path);
    await expect(page).toHaveURL(
      origin +
        '/login' +
        (path === '/app' ? '' : '?returnTo=' + encodeURIComponent(path)),
    );
    await expect(
      page.getByRole('heading', { name: 'Sign in to RetailFlow' }),
    ).toBeVisible();
    await expect(
      page.getByRole('navigation', { name: 'Workspace' }),
    ).toHaveCount(0);
  }
  expect(business).toEqual([]);
});

test('restores a legacy sign-in link to protected settings and keeps access across navigation', async ({
  page,
}) => {
  const fixture = await provider(page);
  await page.goto('/sign-in?returnTo=%2Fapp%2Fsettings');
  await expect(page).toHaveURL(origin + '/login?returnTo=%2Fapp%2Fsettings');
  await page.getByRole('button', { name: 'Continue to sign in' }).click();
  await expect(page).toHaveURL(origin + '/app/settings');
  await expect(
    page.getByRole('heading', { name: 'Casey Rivera' }),
  ).toBeVisible();
  await expect(
    page.getByRole('combobox', { name: 'Current store' }),
  ).toHaveCount(0);
  await page
    .getByRole('navigation', { name: 'Workspace' })
    .getByRole('link', { name: 'Orders' })
    .click();
  await expect(page).toHaveURL(origin + '/app/orders');
  await page
    .getByRole('button', { name: 'User menu for Casey Rivera' })
    .click();
  await page.getByRole('menuitem', { name: 'Settings' }).click();
  await expect(page.getByRole('heading', { name: 'Settings' })).toBeVisible();
  expect(fixture.exchanges()).toBe(1);
});

for (const target of ['//outside.test/', '/login?returnTo=/login']) {
  test(
    'falls back to overview without redirect loops for ' + target,
    async ({ page }) => {
      const fixture = await provider(page);
      await page.goto('/login?returnTo=' + encodeURIComponent(target));
      await page.getByRole('button', { name: 'Continue to sign in' }).click();
      await expect(page).toHaveURL(origin + '/app');
      await expect(
        page.getByRole('heading', { name: 'Dashboard overview' }),
      ).toBeVisible();
      expect(fixture.exchanges()).toBe(1);
    },
  );
}

test('blocked OIDC transaction storage leaves public browsing usable and workspace closed', async ({
  page,
}) => {
  await page.addInitScript(() => {
    Object.defineProperty(window, 'sessionStorage', {
      get() {
        throw new DOMException('Storage blocked', 'SecurityError');
      },
    });
  });
  await page.goto('/features');
  await expect(
    page.getByRole('heading', { name: 'One workspace for your stores' }),
  ).toBeVisible();
  await page.goto('/app/settings');
  await expect(
    page.getByRole('heading', { name: 'Sign-in unavailable' }),
  ).toBeVisible();
  await page
    .getByRole('navigation', { name: 'Main' })
    .getByRole('link', { name: 'Architecture' })
    .click();
  await expect(page.getByRole('heading', { level: 1 })).toHaveText(
    'How an order moves through RetailFlow',
  );
  await expect(page.getByRole('navigation', { name: 'Workspace' })).toHaveCount(
    0,
  );
});
