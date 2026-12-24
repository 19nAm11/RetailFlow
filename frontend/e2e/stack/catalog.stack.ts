import { expect } from '@playwright/test';
import { test, signOut, checkStock, postResponse } from './fixtures';

test('MFA admin creates a product and a manager receives its first delivery', async ({
  workspace,
}) => {
  const {
    page,
    signIn,
    seed: { north },
  } = workspace;
  await signIn('admin', '/app/products');
  const sku = 'PLATE-03';
  // Exercise untrusted persisted text through the real API, database and browser.
  const name =
    'Stoneware <img src=x data-rf-probe=product onerror="document.body.dataset.rfProbe=1">';
  const reason =
    'Opening delivery <img src=x data-rf-probe=reason onerror="document.body.dataset.rfProbe=1">';
  await page.getByRole('button', { name: 'Add product' }).click();
  const form = page.getByRole('dialog', { name: 'Add product' });
  await form.getByLabel('SKU').fill(sku);
  await form.getByLabel('Product name').fill(name);
  await form.getByLabel('Unit price (USD)').fill('17.95');
  const created = postResponse(page, '/products');
  await form.getByRole('button', { name: 'Create product' }).click();
  const response = await created;
  expect(response.status()).toBe(201);
  const product = await response.json();
  expect(product).toMatchObject({ sku, name, isActive: true });
  await expect(page.getByRole('row').filter({ hasText: sku })).toContainText(
    '$17.95',
  );
  await expect(
    page
      .getByRole('row')
      .filter({ hasText: sku })
      .getByText(name, { exact: true }),
  ).toBeVisible();
  await expect(page.locator('[data-rf-probe]')).toHaveCount(0);
  await expect(page.locator('body')).not.toHaveAttribute('data-rf-probe', '1');
  await signOut(page);

  await signIn('manager', '/app/inventory');
  await page.getByLabel('Current store').selectOption(north.id);
  await page.getByRole('button', { name: 'Adjust stock' }).click();
  const dialog = page.getByRole('dialog', { name: 'Adjust stock' });
  await dialog.getByLabel('Product', { exact: true }).selectOption(product.id);
  await dialog.getByRole('button', { name: 'Continue' }).click();
  await expect(
    dialog.getByText('This product has no recorded balance here.', {
      exact: false,
    }),
  ).toBeVisible();
  await dialog.getByLabel('Adjustment type').selectOption('receipt');
  await dialog.getByLabel('Quantity', { exact: true }).fill('15');
  await dialog.getByLabel('Reason', { exact: true }).fill(reason);
  const received = postResponse(page, '/inventory/adjustments');
  await dialog.getByRole('button', { name: 'Save adjustment' }).click();
  const receipt = await received;
  expect(receipt.status()).toBe(201);
  expect(await receipt.json()).toMatchObject({
    storeId: north.id,
    productId: product.id,
    kind: 'receipt',
    onHandDelta: 15,
    reservedDelta: 0,
    reason,
    before: { onHand: 0, reserved: 0, available: 0 },
    after: { onHand: 15, reserved: 0, available: 15 },
  });
  await expect(dialog).toHaveCount(0);
  await checkStock(page, { name, sku }, 15, 0, 15);

  await page.getByRole('button', { name: 'Adjust stock' }).click();
  await dialog.getByLabel('Product', { exact: true }).selectOption(product.id);
  await dialog.getByRole('button', { name: 'Continue' }).click();
  await dialog.getByLabel('Adjustment type').selectOption('correction');
  await dialog.getByLabel('Quantity', { exact: true }).fill('-2');
  await dialog.getByLabel('Reason code').fill('COUNT_LOSS');
  const corrected = postResponse(page, '/inventory/adjustments');
  await dialog.getByRole('button', { name: 'Save adjustment' }).click();
  const correction = await corrected;
  expect(correction.status()).toBe(201);
  const movement = await correction.json();
  expect(movement).toMatchObject({
    storeId: north.id,
    productId: product.id,
    kind: 'correction',
    reasonCode: 'COUNT_LOSS',
    onHandDelta: -2,
    reservedDelta: 0,
    after: { onHand: 13, available: 13, reserved: 0 },
  });
  await checkStock(page, { name, sku }, 13, 0, 13);
  await page
    .getByRole('link', { name: 'Movement history', exact: true })
    .click();
  const rows = page
    .getByRole('table', { name: 'Inventory movements' })
    .getByRole('row')
    .filter({ hasText: sku });
  await expect(rows).toHaveCount(2);
  const loss = rows.filter({ hasText: 'COUNT_LOSS' });
  await expect(loss).toContainText('Manual correction');
  await expect(
    loss.getByRole('cell', { name: '-2', exact: true }),
  ).toBeVisible();
  await expect(loss).toContainText(movement.actor.userId);
  await expect(loss.locator('time')).toHaveAttribute(
    'datetime',
    movement.occurredAt,
  );
  const receiptRow = rows.filter({ hasText: reason });
  await expect(receiptRow).toContainText('+15');
  await expect(receiptRow).toContainText(reason);
  await expect(page.locator('[data-rf-probe]')).toHaveCount(0);
  await expect(page.locator('body')).not.toHaveAttribute('data-rf-probe', '1');
});
