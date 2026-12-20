import { expect, test as base } from '@playwright/test';
import type { Page } from '@playwright/test';
import { buildDataset } from '../src/app/public/demo/fixtures';

const data = buildDataset();
const usd = (cents: number) =>
  (cents / 100).toLocaleString('en-US', { style: 'currency', currency: 'USD' });
const demoNav = (page: Page) =>
  page.getByRole('navigation', { name: 'Demo pages' });
const metric = (page: Page, label: string) =>
  page
    .locator('main dt')
    .filter({ hasText: new RegExp('^' + label + '$') })
    .locator('..')
    .locator('dd');

// Audit every test including filter changes, keyboard navigation and dialogs.
const test = base.extend({
  page: async ({ page, baseURL }, use) => {
    const violations: string[] = [];
    await page.route('**/*', async (route) => {
      const req = route.request();
      const url = new URL(req.url());
      const headers = await req.allHeaders();
      if (
        url.origin !== baseURL ||
        req.method() !== 'GET' ||
        headers.authorization ||
        headers.cookie ||
        ![
          'document',
          'script',
          'stylesheet',
          'image',
          'font',
          'other',
        ].includes(req.resourceType()) ||
        /^\/api(?:\/|$)|\.well-known|\/AuthRoutes|\/session\.ts|oidc-client/.test(
          url.pathname,
        )
      ) {
        violations.push(
          req.method() + ' ' + req.resourceType() + ' ' + url.pathname,
        );
        return route.abort();
      }
      await route.continue();
    });
    await use(page);
    expect(violations).toEqual([]);
    expect(await page.context().cookies()).toEqual([]);
  },
});

test('each direct demo route loads only public assets and offers no writes', async ({
  page,
}) => {
  for (const path of [
    '',
    '/stores',
    '/products',
    '/inventory',
    '/orders',
    '/analytics',
  ]) {
    const response = await page.goto('/demo' + path);
    expect(response?.status()).toBe(200);
    await expect(demoNav(page).getByRole('link')).toHaveCount(6);
    await expect(page.getByText('Demo Environment')).toBeVisible();
    await expect(page.getByRole('link', { name: 'Sign Up' })).toHaveAttribute(
      'href',
      '/register',
    );
    await expect(
      page.locator(
        'main form,main [href^="/app"],main [href^="/sample"],main input:not([type="search"])',
      ),
    ).toHaveCount(0);
    await expect(
      page.getByRole('button', {
        name: /create|submit|confirm|cancel|receive|reserve|adjust|deactivate|delete|edit|save/i,
      }),
    ).toHaveCount(0);
    expect(
      await page.evaluate(() => [localStorage.length, sessionStorage.length]),
    ).toEqual([0, 0]);
  }
});

test('dashboard, store selection and analytics agree with confirmed order items', async ({
  page,
}) => {
  await page.goto('/demo?store=unknown');
  await expect(page.getByLabel('Store', { exact: true })).toHaveValue('');
  for (const [label, value] of Object.entries({
    'Total stores': '5',
    'Total products': '100',
    'Confirmed sales': '$67,014.65',
    'Available inventory': '17,496',
    'Active reservations': '10',
    'Low-stock alerts': '59',
  })) {
    await expect(metric(page, label)).toHaveText(value);
  }
  await expect(
    page.getByRole('table', { name: 'Recent orders' }).getByRole('row'),
  ).toHaveCount(6);
  await page.getByLabel('Store', { exact: true }).selectOption('DT01');
  await expect(page).toHaveURL('/demo?store=DT01');
  const confirmed = data.orders.filter(
    (o) => o.store.id === 'DT01' && o.status === 'CONFIRMED',
  );
  const lines = confirmed.flatMap((o) => o.items);
  const sales = usd(lines.reduce((n, i) => n + i.unitPrice * i.quantity, 0));
  await expect(metric(page, 'Confirmed sales')).toHaveText(sales);
  await expect(metric(page, 'Total stores')).toHaveText('1');
  await expect(metric(page, 'Active reservations')).toHaveText('2');
  await demoNav(page).getByRole('link', { name: 'Analytics' }).press('Enter');
  await expect(page).toHaveURL('/demo/analytics?store=DT01');
  await expect(page.getByRole('heading', { level: 1 })).toBeFocused();
  await expect(metric(page, 'Confirmed sales')).toHaveText(sales);
  await expect(metric(page, 'Confirmed orders')).toHaveText(
    String(confirmed.length),
  );
  await expect(metric(page, 'Units sold')).toHaveText(
    String(lines.reduce((n, line) => n + line.quantity, 0)),
  );
  await page.locator('summary').press('Space');
  const daily = page.getByRole('table', { name: 'Daily confirmed sales' });
  await expect(daily.getByRole('row')).toHaveCount(15);
  await expect(daily.getByRole('row').nth(1)).toContainText('$620.75');
  await expect(
    page
      .getByRole('table', { name: 'Top products by confirmed units' })
      .getByRole('row'),
  ).toHaveCount(6);
  await page.reload();
  await expect(metric(page, 'Confirmed sales')).toHaveText(sales);
});

test('store details, keyboard focus, inventory scope and alerts work on mobile', async ({
  page,
}) => {
  await page.setViewportSize({ width: 375, height: 820 });
  await page.goto('/demo/stores');
  await page.getByRole('searchbox').fill('lakeside');
  const store = page.getByRole('button', { name: 'Lakeside Plaza' });
  await expect(page.getByRole('row')).toHaveCount(2);
  await store.press('Enter');
  await expect(page.getByRole('dialog')).toContainText('Birchwater');
  await page.keyboard.press('Escape');
  await expect(store).toBeFocused();
  await store.press('Enter');
  await page.getByRole('link', { name: 'View store inventory' }).press('Enter');
  await expect(page).toHaveURL('/demo/inventory?store=LS02');
  await expect(page.getByLabel('Store', { exact: true })).toHaveValue('LS02');
  await expect(page.getByRole('cell', { name: 'Lakeside Plaza' })).toHaveCount(
    10,
  );
  await page.getByRole('button', { name: 'Next' }).click();
  await expect(page.getByText('11–20 of 100')).toBeVisible();
  await page.getByLabel('Store', { exact: true }).selectOption('DT01');
  await expect(page.getByText('1–10 of 100')).toBeVisible();
  await page.getByLabel('Stock status').selectOption('low');
  await page.getByRole('searchbox').fill('rf-0001');
  const row = page.getByRole('row', { name: /Canvas tote/ });
  await expect(row.getByRole('cell')).toHaveText([
    'Downtown Market',
    '0',
    '0',
    '0',
    '5',
    'Low stock',
  ]);
  const table = page.getByRole('region', { name: 'Demo inventory table' });
  await expect(table).toHaveAttribute('tabindex', '0');
  await table.press('ArrowRight');
  await expect
    .poll(() => table.evaluate((node) => node.scrollLeft))
    .toBeGreaterThan(0);
  expect(
    await page.evaluate(() => document.documentElement.scrollWidth),
  ).toBeLessThanOrEqual(375);
});

test('keyboard pagination retains focus at the first and last page', async ({
  page,
}) => {
  await page.goto('/demo/products');
  const next = page.getByRole('button', { name: 'Next', exact: true });
  const previous = page.getByRole('button', { name: 'Previous', exact: true });
  await next.press('Enter');
  await previous.press('Enter');
  await expect(previous).toBeDisabled();
  await expect(next).toBeFocused();
  for (let i = 1; i < 10; i++) await next.press('Enter');
  await expect(page.getByText('91–100 of 100')).toBeVisible();
  await expect(next).toBeDisabled();
  await expect(previous).toBeFocused();
});

test('SKU search uses current prices and respects active status and empty results', async ({
  page,
}) => {
  await page.goto('/demo/products');
  await page.getByRole('searchbox').fill('rf-0001');
  await expect(page.getByRole('row', { name: /Canvas tote/ })).toContainText(
    '$24.00',
  );
  await page.getByLabel('Product status').selectOption('Inactive');
  await expect(page.getByText(/No matching records/)).toBeVisible();
  await page.getByRole('searchbox').clear();
  await expect(page.getByText('1–5 of 5')).toBeVisible();
  await page.getByLabel('Product status').selectOption('Active');
  await expect(page.getByText('1–10 of 95')).toBeVisible();
});

test('order status and historical snapshots are inspectable without action controls', async ({
  page,
}) => {
  await page.goto('/demo/orders');
  const filter = page.getByLabel('Order status');
  for (const status of ['RESERVED', 'CONFIRMED', 'EXPIRED', 'CANCELLED']) {
    await filter.selectOption(status);
    const label = status[0] + status.slice(1).toLowerCase();
    await expect(
      page.getByRole('cell', { name: label, exact: true }),
    ).toHaveCount(10);
    await page.locator('tbody button').first().press('Enter');
    const dialog = page.getByRole('dialog');
    await expect(dialog).toContainText('Historical unit prices');
    await expect(dialog.getByRole('button')).toHaveCount(1);
    await expect(
      dialog.getByRole('button', { name: 'Close dialog' }),
    ).toBeVisible();
    await page.keyboard.press('Escape');
  }
  await page.getByRole('searchbox').fill('RF-10001');
  await page.getByRole('button', { name: 'RF-10001' }).click();
  await expect(page.getByRole('dialog')).toContainText('RF-0001 · 1 × $22.50');
  await page.keyboard.press('Escape');
  await expect(page.getByRole('button', { name: 'RF-10001' })).toBeFocused();
});
