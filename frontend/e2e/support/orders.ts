import { expect, type Page } from '@playwright/test';

export async function addOrderItem(
  page: Page,
  item: { sku: string; id: string },
) {
  await page.getByRole('button', { name: 'Add product' }).click();
  const picker = page.getByRole('dialog', { name: 'Add a product' });
  await picker.getByLabel('Search products').fill(item.sku);
  await picker.getByRole('button', { name: 'Search', exact: true }).click();
  await picker.getByLabel('Product', { exact: true }).selectOption(item.id);
  await picker.getByRole('button', { name: 'Add to order' }).click();
  await expect(picker).toHaveCount(0);
}
