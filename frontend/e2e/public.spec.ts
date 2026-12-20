import { expect, test } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';

const pages = [
  ['/', 'Inventory Management Built for Modern Retail'],
  ['/features', 'One workspace for your stores'],
  ['/architecture', 'How an order moves through RetailFlow'],
  ['/demo', 'Retail overview'],
  ['/demo/stores', 'Stores'],
  ['/demo/products', 'Products'],
  ['/demo/inventory', 'Inventory'],
  ['/demo/orders', 'Orders'],
  ['/demo/analytics', 'Sales analytics'],
  ['/register', 'Get access to RetailFlow'],
] as const;

test('anonymous routes have no business or identity traffic even during an outage', async ({
  page,
}) => {
  const requests: string[] = [];
  await page.route(
    /\/api\/v1\/|identity\.retailflow\.test|\.well-known\/openid-configuration/,
    (route) => {
      requests.push(new URL(route.request().url()).pathname);
      return route.abort();
    },
  );
  for (const [path, heading] of pages) {
    const response = await page.goto(path);
    expect(response?.status()).toBe(200);
    await expect(
      page.getByRole('heading', { name: heading, level: 1 }),
    ).toBeVisible();
    await expect(
      page.getByRole('navigation', { name: 'Workspace' }),
    ).toHaveCount(0);
    await expect(
      page.getByText(
        /Casey Rivera|Demo North|Brooklyn Central|Dashboard overview/,
      ),
    ).toHaveCount(0);
    if (path.startsWith('/demo')) {
      await expect(page.getByText('Demo Environment')).toBeVisible();
      await expect(page.getByText('Read-only · Fictional data')).toBeVisible();
    }
  }
  expect(requests).toEqual([]);
});

test('unknown addresses display a public 404 without entering login', async ({
  page,
}) => {
  for (const path of [
    '/missing',
    '/FEATURES',
    '/Login',
    '/sample/Products',
    '/demo/orders/new',
    '/demo/settings',
    '/demo/Orders',
    '/app/not-a-route',
    '/app/orders/invalid',
    '/unknown/path',
    '/app/stores/bad-id',
    '/app/analytics/extra',
  ]) {
    const response = await page.goto(path);
    expect(response?.status()).toBe(404);
    await expect(
      page.getByRole('heading', { name: 'Page not found' }),
    ).toBeVisible();
    await expect(page.getByText('404')).toBeVisible();
    await expect(
      page.getByRole('navigation', { name: 'Workspace' }),
    ).toHaveCount(0);
  }
  await page.getByRole('link', { name: 'Return home' }).click();
  await expect(page).toHaveURL('/');
});

test('development sample mode cannot open protected routes', async ({
  page,
}) => {
  await page.goto('/app/orders');
  await expect(page).toHaveURL(/\/login\?returnTo=%2Fapp%2Forders$/);
  await expect(
    page.getByRole('heading', { name: 'Sign-in unavailable' }),
  ).toBeVisible();
  await expect(page.getByRole('navigation', { name: 'Workspace' })).toHaveCount(
    0,
  );
  await page
    .getByRole('navigation', { name: 'Main' })
    .getByRole('link', { name: 'Home' })
    .click();
  await expect(page).toHaveURL('/');
});

test('mobile navigation opens by keyboard, restores focus and focuses destinations', async ({
  page,
}) => {
  await page.setViewportSize({ width: 375, height: 820 });
  await page.goto('/');
  const open = page.getByRole('button', { name: 'Open navigation' });
  await open.focus();
  await page.keyboard.press('Enter');
  const drawer = page.getByRole('dialog');
  await expect(drawer).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(open).toBeFocused();
  await open.click();
  await drawer.getByRole('link', { name: 'Features' }).press('Enter');
  await expect(page).toHaveURL('/features');
  await expect(drawer).toHaveCount(0);
  await expect(page.getByRole('heading', { level: 1 })).toBeFocused();
});

test('public pages reflow with accessible navigation and contrast', async ({
  page,
}) => {
  test.setTimeout(90000);
  for (const width of [320, 768, 1440]) {
    await page.setViewportSize({ width, height: 880 });
    for (const [path] of pages) {
      await page.goto(path);
      await expect(page.getByRole('heading', { level: 1 })).toBeVisible();
      expect(
        await page.evaluate(() => document.documentElement.scrollWidth),
        path,
      ).toBeLessThanOrEqual(width);
      if (width === 768) continue;
      const result = await new AxeBuilder({ page })
        .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
        .analyze();
      expect
        .soft(
          result.violations.map((v) => [v.id, v.nodes.map((n) => n.target)]),
          path,
        )
        .toEqual([]);
    }
  }
});

test('desktop keyboard users can skip navigation and follow a public call to action', async ({
  page,
}) => {
  await page.goto('/');
  const skip = page.getByRole('link', { name: 'Skip to main content' });
  await expect(skip).toBeAttached();
  await page.keyboard.press('Tab');
  await expect(skip).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(page.getByRole('main')).toBeFocused();
  await page.keyboard.press('Tab');
  await expect(
    page
      .getByRole('main')
      .getByRole('link', { name: 'Explore Live Demo' })
      .first(),
  ).toBeFocused();
  await page.keyboard.press('Tab');
  await expect(
    page.getByRole('main').getByRole('link', { name: 'Get Started' }).first(),
  ).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(page).toHaveURL('/register');
  await expect(page.getByRole('heading', { level: 1 })).toBeFocused();
  await expect(page.getByRole('heading', { level: 1 })).toHaveCSS(
    'outline-style',
    'solid',
  );
});
test('fictional preview updates every screen without fetching business data', async ({
  page,
}) => {
  const traffic: string[] = [];
  page.on('request', (req) => {
    if (['xhr', 'fetch'].includes(req.resourceType()))
      traffic.push(new URL(req.url()).pathname);
  });
  await page.goto('/');
  const preview = page.getByRole('region', {
    name: 'Interactive product preview',
  });
  await expect(
    preview.getByText('Fictional data', { exact: true }),
  ).toBeVisible();
  await expect(preview.getByText('$27,500')).toBeVisible();
  await expect(preview.getByRole('img')).toHaveAccessibleName(/Mon \$2,120/);
  for (const width of [1440, 320]) {
    await page.setViewportSize({ width, height: 860 });
    const store = preview.getByLabel('Preview store');
    await store.selectOption('Downtown Store');
    await expect(preview.locator('dl dd')).toHaveText([
      '$27,500',
      '328',
      '12',
      '2',
    ]);
    const inventory = preview.getByRole('button', { name: 'Inventory' });
    await inventory.press('Enter');
    await expect(inventory).toHaveAttribute('aria-pressed', 'true');
    const row = preview.getByRole('row', { name: /Canvas tote/ });
    await expect(row.getByRole('cell')).toHaveText([
      '12',
      '3',
      '9',
      '10',
      'Low stock',
    ]);
    await expect(
      preview.getByRole('row', { name: /Field jacket/ }).getByRole('cell'),
    ).toHaveText(['7', '2', '5', '5', 'Low stock']);
    await store.selectOption('Lakeside Store');
    await expect(row.getByRole('cell')).toHaveText([
      '24',
      '2',
      '22',
      '10',
      'Above threshold',
    ]);
    expect(
      await page.evaluate(() => document.documentElement.scrollWidth),
    ).toBeLessThanOrEqual(width);
    await preview.getByRole('button', { name: 'Orders' }).click();
    await preview.getByLabel('Preview order status').selectOption('Reserved');
    await expect(preview.getByRole('row')).toHaveCount(2);
    await expect(preview.getByText('#2081')).toBeVisible();
    await preview.getByRole('button', { name: 'Analytics' }).press('Space');
    await expect(preview.getByRole('img')).toHaveCount(2);
    await expect(
      preview.getByRole('img', { name: /Confirmed orders by day/ }),
    ).toHaveAccessibleName(/Mon 39/);
    await expect(preview.getByText('$26,760')).toBeVisible();
    await preview.getByRole('button', { name: 'Dashboard' }).click();
    expect(
      await page.evaluate(() => document.documentElement.scrollWidth),
    ).toBeLessThanOrEqual(width);
  }
  expect(traffic).toEqual([]);
  await page.getByRole('link', { name: 'Explore Live Demo' }).first().click();
  await expect(page).toHaveURL('/demo');
});

test('direct entry metadata and SPA transitions keep private routes out of the index', async ({
  page,
  request,
}) => {
  const descriptions = new Set<string>();
  for (const [path] of [
    ...pages,
    ['/app/orders', ''],
    ['/auth/callback', ''],
    ['/login', ''],
    ['/missing', ''],
  ] as const) {
    const response = await request.get(path + '?validation=ignored-value', {
      headers: { Accept: 'text/html' },
    });
    const html = await response.text();
    expect(html).not.toContain('ignored-value');
    expect(html).toContain('property="og:title"');
    expect(html).toContain('property="og:description"');
    if (pages.some(([url]) => url === path)) {
      expect(html).toContain('content="index, follow"');
      const description = html.match(
        /name="description" content="([^"]+)"/,
      )?.[1];
      expect(description).toBeTruthy();
      descriptions.add(description!);
    } else expect(html).toContain('content="noindex, nofollow"');
  }
  expect(descriptions.size).toBe(pages.length);
  await page.goto('/');
  const nav = page.getByRole('navigation', { name: 'Main' });
  const robots = page.locator('meta[name="robots"]');
  await nav.getByRole('link', { name: 'Sign In' }).click();
  await expect(robots).toHaveAttribute('content', /noindex/);
  await nav.getByRole('link', { name: 'Architecture' }).click();
  await expect(page).toHaveTitle('Architecture | RetailFlow');
  await expect(robots).toHaveAttribute('content', 'index, follow');
  await expect(page.locator('meta[property="og:title"]')).toHaveAttribute(
    'content',
    'Architecture | RetailFlow',
  );
});
