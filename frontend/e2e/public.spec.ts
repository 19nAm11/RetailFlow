import { expect, test } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';

const pages = [
  ['/', 'Inventory and orders, in sync.'],
  ['/features', 'One workspace for your stores'],
  ['/architecture', 'How an order moves through RetailFlow'],
  ['/demo', 'Try a stock reservation'],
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
    if (path === '/demo')
      await page.getByRole('button', { name: 'Reserve 3 units' }).click();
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
    page.getByRole('main').getByRole('link', { name: 'Get Started' }),
  ).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(page).toHaveURL('/register');
  await expect(page.getByRole('heading', { level: 1 })).toBeFocused();
});
