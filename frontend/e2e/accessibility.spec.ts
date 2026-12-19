import AxeBuilder from '@axe-core/playwright';
import { expect, test } from '@playwright/test';

const routes = [
  ['/sample', 'Dashboard overview'],
  ['/sample/stores', 'Stores'],
  ['/sample/products', 'Products'],
  ['/sample/inventory', 'Inventory'],
  ['/sample/orders', 'Orders'],
  ['/sample/analytics', 'Analytics'],
] as const;

for (const width of [320, 375, 768, 1440]) {
  test(`all workspace pages reflow at ${width}px`, async ({ page }) => {
    await page.setViewportSize({ width, height: 900 });
    for (const [path, title] of routes) {
      await page.goto(path);
      await expect(
        page.getByRole('heading', { level: 1, name: title }),
      ).toBeVisible();
      const scrollWidth = await page.evaluate(
        () => document.documentElement.scrollWidth,
      );
      expect(scrollWidth, `Document width for ${path}`).toBeLessThanOrEqual(
        width,
      );
      const tables = page.getByRole('table');
      for (const table of await tables.all()) {
        await expect(table).toHaveAccessibleName(/.+/);
        for (const heading of await table.locator('thead th').all()) {
          await expect(heading).toHaveAttribute('scope', 'col');
        }
      }
    }
  });
}

test('automated accessibility scan of representative desktop and mobile views', async ({
  page,
}) => {
  test.setTimeout(90_000);
  for (const width of [375, 1440]) {
    await page.setViewportSize({ width, height: 900 });
    for (const [path, title] of routes) {
      await page.goto(path);
      await expect(
        page.getByRole('heading', { level: 1, name: title }),
      ).toBeVisible();
      const results = await new AxeBuilder({ page })
        .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
        .analyze();
      expect
        .soft(
          results.violations.map(({ id, nodes }) => ({
            id,
            targets: nodes.map((node) => node.target),
          })),
          `${width}px ${path}`,
        )
        .toEqual([]);
    }
  }
});

test('keyboard can scroll a narrow data table and escape a labeled dialog', async ({
  page,
}) => {
  await page.setViewportSize({ width: 320, height: 700 });
  await page.goto('/sample/orders');
  const region = page.getByRole('region', { name: 'Recent orders table' });
  await expect(region).toHaveAccessibleDescription(
    'Scroll horizontally to see more columns.',
  );
  await expect(region).toHaveAttribute('tabindex', '0');
  await region.focus();
  await page.keyboard.press('ArrowRight');
  await expect
    .poll(() => region.evaluate((element) => element.scrollLeft))
    .toBeGreaterThan(0);
  const menu = page.getByRole('button', { name: 'Open navigation' });
  await menu.focus();
  await page.keyboard.press('Enter');
  const drawer = page.getByRole('dialog', { name: 'RetailFlow navigation' });
  await expect(drawer).toBeVisible();
  for (let i = 0; i < 10; i++) {
    await page.keyboard.press('Tab');
    expect(
      await drawer.evaluate((element) =>
        element.contains(document.activeElement),
      ),
    ).toBe(true);
  }
  await page.keyboard.press('Escape');
  await expect(menu).toBeFocused();
  await page.setViewportSize({ width: 1440, height: 900 });
  await expect(region).not.toHaveAttribute('tabindex', '0');
});

test('control and focus boundary colors meet non-text contrast', async ({
  page,
}) => {
  await page.goto('/sample');
  const contrast = await page.evaluate(() => {
    const styles = getComputedStyle(document.documentElement);
    const luminance = (hex: string) =>
      hex
        .match(/[\da-f]{2}/gi)!
        .map((value) => parseInt(value, 16) / 255)
        .map((channel) =>
          channel <= 0.04045
            ? channel / 12.92
            : ((channel + 0.055) / 1.055) ** 2.4,
        )
        .reduce(
          (sum, channel, index) =>
            sum + channel * [0.2126, 0.7152, 0.0722][index]!,
          0,
        );
    const color = (token: string) =>
      luminance(
        styles
          .getPropertyValue(token)
          .trim()
          .replace(/^#fff$/, '#ffffff'),
      );
    return ['--control-border', '--focus'].flatMap((foreground) =>
      ['--surface', '--canvas', '--subtle'].map((background) => {
        const values = [color(foreground), color(background)].sort(
          (a, b) => b - a,
        );
        return (values[0]! + 0.05) / (values[1]! + 0.05);
      }),
    );
  });
  for (const ratio of contrast) expect(ratio).toBeGreaterThanOrEqual(3);
});

test('sales chart has a keyboard-operable exact-data table', async ({
  page,
}) => {
  await page.setViewportSize({ width: 320, height: 700 });
  await page.goto('/sample');
  const disclosure = page.getByText('View sales comparison data', {
    exact: true,
  });
  await disclosure.focus();
  await page.keyboard.press('Enter');
  const table = page.getByRole('table', { name: 'Sales comparison' });
  await expect(table).toBeVisible();
  await expect(
    table.getByRole('columnheader', { name: 'Current period' }),
  ).toBeVisible();
  await expect(
    table.getByRole('columnheader', { name: 'Previous period' }),
  ).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(
    320,
  );
});
