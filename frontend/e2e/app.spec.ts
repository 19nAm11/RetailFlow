import { expect, test } from '@playwright/test';

test('renders the RetailFlow shell without backend services', async ({
  page,
}) => {
  await page.goto('/sample');

  await expect(page).toHaveTitle('Overview | RetailFlow');
  await expect(
    page.getByRole('main').getByRole('heading', { name: 'Dashboard overview' }),
  ).toBeVisible();
});

test('renders each page on direct load with the correct navigation state', async ({
  page,
}) => {
  const routes = [
    ['/sample', 'Overview', 'Dashboard overview'],
    ['/sample/stores', 'Stores', 'Stores'],
    ['/sample/products', 'Products', 'Products'],
    ['/sample/inventory', 'Inventory', 'Inventory'],
    ['/sample/orders', 'Orders', 'Orders'],
    ['/sample/analytics', 'Analytics', 'Analytics'],
  ] as const;
  for (const [path, link, heading] of routes) {
    await page.goto(path);
    await expect(page).toHaveTitle(`${link} | RetailFlow`);
    await expect(
      page.getByRole('heading', { level: 1, name: heading }),
    ).toBeVisible();
    await expect(
      page
        .getByRole('navigation', { name: 'Workspace' })
        .getByRole('link', { name: link, exact: true }),
    ).toHaveAttribute('aria-current', 'page');
  }
  await page.goto('/unknown');
  await expect(
    page.getByRole('heading', { name: 'Page not found' }),
  ).toBeVisible();
});

test('preserves the current store across navigation and scopes page data', async ({
  page,
}) => {
  await page.goto('/sample');
  const store = page.getByRole('combobox', { name: 'Current store' });
  await store.focus();
  await store.selectOption('brooklyn-central');
  await expect(store).toBeFocused();
  await expect(
    page.getByRole('table', { name: 'Recent orders' }).getByRole('row'),
  ).toHaveCount(3);

  const navigation = page.getByRole('navigation', { name: 'Workspace' });
  await navigation.getByRole('link', { name: 'Inventory' }).click();
  await expect(page).toHaveURL(/\/inventory\?store=brooklyn-central$/);
  await expect(
    page.getByRole('heading', { name: 'Inventory', level: 1 }),
  ).toBeFocused();
  await expect(page.getByRole('table').getByRole('row')).toHaveCount(4);
  await expect(page.getByRole('table').getByText('Manhattan West')).toHaveCount(
    0,
  );
  await page.reload();
  await expect(store).toHaveValue('brooklyn-central');
  await navigation.getByRole('link', { name: 'Analytics' }).click();
  await expect(
    page.getByText(
      'Review confirmed sales and order status for Brooklyn Central.',
    ),
  ).toBeVisible();
  await page.goBack();
  await expect(
    page.getByRole('heading', { name: 'Inventory', level: 1 }),
  ).toBeFocused();

  await navigation.getByRole('link', { name: 'Stores' }).click();
  await page
    .getByRole('link', { name: 'View inventory for Queens North' })
    .click();
  await expect(store).toHaveValue('queens-north');
  await expect(page.getByRole('table').getByText('Queens North')).toHaveCount(
    3,
  );
});

test('supports the skip link and keyboard interaction with the user menu', async ({
  page,
}) => {
  await page.goto('/sample/orders?store=queens-north');
  await expect(
    page.getByRole('heading', { name: 'Orders', level: 1 }),
  ).toBeVisible();
  await page.keyboard.press('Tab');
  await expect(
    page.getByRole('link', { name: 'Skip to main content' }),
  ).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(page.getByRole('main')).toBeFocused();

  const user = page.getByRole('button', { name: 'User menu for Alex Morgan' });
  await user.focus();
  await page.keyboard.press('ArrowDown');
  await expect(
    page.getByRole('menuitem', { name: 'Store directory' }),
  ).toBeFocused();
  await page.keyboard.press('Escape');
  await expect(user).toBeFocused();
  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('ArrowDown');
  await expect(
    page.getByRole('menuitem', { name: 'Show all stores' }),
  ).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(
    page.getByRole('combobox', { name: 'Current store' }),
  ).toHaveValue('all');
  await expect(user).toBeFocused();

  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('Enter');
  await expect(
    page.getByRole('heading', { name: 'Stores', level: 1 }),
  ).toBeFocused();
});

test('filters, clears and exports the visible orders', async ({ page }) => {
  await page.goto('/sample');
  const table = page.getByRole('table', { name: 'Recent orders' });
  await expect(table.getByRole('row')).toHaveCount(7);
  await page.getByLabel('Reporting period').selectOption('week');
  await expect(table.getByRole('row')).toHaveCount(6);
  await page
    .getByRole('combobox', { name: 'Order status' })
    .selectOption('Confirmed');
  await expect(table.getByRole('row')).toHaveCount(3);
  await page.getByLabel('Search orders').fill('missing store');
  await expect(page.getByText('No orders match your filters.')).toBeVisible();
  await page.getByRole('button', { name: 'Clear filters' }).click();
  await expect(table.getByRole('row')).toHaveCount(6);

  const exportButton = page.getByRole('button', { name: 'Export orders' });
  await exportButton.click();
  await expect(
    page.getByRole('dialog', { name: 'Export orders' }),
  ).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(exportButton).toBeFocused();

  await exportButton.click();
  const download = page.waitForEvent('download');
  await page.getByRole('button', { name: 'Download CSV' }).click();
  await expect(page.getByText('Your order export is ready.')).toBeVisible();
  expect((await download).suggestedFilename()).toBe('retailflow-orders.csv');
  await page
    .getByRole('button', {
      name: 'Dismiss notification: Your order export is ready.',
    })
    .click();
  await expect(page.getByText('Your order export is ready.')).toBeHidden();
});

for (const width of [1440, 768, 375]) {
  test(`fits the viewport at ${width}px`, async ({ page }) => {
    await page.setViewportSize({ width, height: 900 });
    await page.goto('/sample');
    await expect(
      page.getByRole('heading', { name: 'Dashboard overview' }),
    ).toBeVisible();
    expect(
      await page.evaluate(() => document.documentElement.scrollWidth),
    ).toBe(width);

    const menu = page.getByRole('button', { name: 'Open navigation' });
    if (width < 900) {
      await menu.click();
      const drawer = page.getByRole('dialog', {
        name: 'RetailFlow navigation',
      });
      await expect(drawer).toBeVisible();
      await expect(
        drawer.getByRole('link', { name: 'Overview' }),
      ).toHaveAttribute('aria-current', 'page');
      await page.keyboard.press('Escape');
      await expect(menu).toBeFocused();
      await page.keyboard.press('Enter');
      await drawer.getByRole('link', { name: 'Orders' }).click();
      await expect(drawer).toBeHidden();
      await expect(page).toHaveURL(/\/orders$/);
      await expect(
        page.getByRole('heading', { name: 'Orders', level: 1 }),
      ).toBeFocused();
      expect(
        await page.evaluate(() => document.documentElement.scrollWidth),
      ).toBe(width);
    } else {
      await expect(
        page.getByRole('navigation', { name: 'Workspace' }),
      ).toBeVisible();
    }
  });
}

test('returns focus to the desktop navigation when resizing an open drawer', async ({
  page,
}) => {
  await page.setViewportSize({ width: 375, height: 900 });
  await page.goto('/sample/products');
  await page.getByRole('button', { name: 'Open navigation' }).click();
  const drawer = page.getByRole('dialog', { name: 'RetailFlow navigation' });
  await expect(drawer).toBeVisible();
  await page.setViewportSize({ width: 1440, height: 900 });
  await expect(drawer).toBeHidden();
  await expect(
    page
      .getByRole('navigation', { name: 'Workspace' })
      .getByRole('link', { name: 'Products' }),
  ).toBeFocused();
});
