import { expect, type Page } from '@playwright/test';
import { addOrderItem } from '../support/orders';
import { test, signOut, checkStock, postResponse } from './fixtures';

async function openStorePage(
  page: Page,
  name: 'Inventory' | 'Orders' | 'Analytics',
  storeId: string,
) {
  await page
    .getByRole('navigation', { name: 'Workspace' })
    .getByRole('link', { name, exact: true })
    .click();
  // The header's store selector is shared across lazy-loaded pages.
  await expect(
    page.getByRole('heading', { name, level: 1, exact: true }),
  ).toBeVisible();
  const picker = page.getByLabel('Current store');
  if ((await picker.inputValue()) !== storeId)
    await picker.selectOption(storeId);
  await expect(picker).toHaveValue(storeId);
}

async function reserve(page: Page, storeId: string, total: string) {
  const reservation = postResponse(page, '/orders');
  await page.getByRole('button', { name: 'Reserve order' }).click();
  const response = await reservation;
  expect(response.status()).toBe(201);
  const order: { id: string; createdAt: string } = await response.json();
  expect(order).toMatchObject({ status: 'reserved', storeId, currency: 'USD' });
  await expect(page.getByText(/Total from the order/)).toContainText(total);
  await page.getByRole('link', { name: 'View order details' }).click();
  await expect(
    page.getByRole('region', { name: 'Order summary' }),
  ).toContainText(order.id);
  return order;
}

async function closeOrder(
  page: Page,
  id: string,
  action: 'confirm' | 'cancel',
) {
  const label = action === 'confirm' ? 'Confirm order' : 'Cancel order';
  const status = action === 'confirm' ? 'Confirmed' : 'Cancelled';
  const summary = page.getByRole('region', { name: 'Order summary' });
  await summary.getByRole('button', { name: label }).click();
  const closed = postResponse(page, '/orders/' + id + '/' + action);
  await page
    .getByRole('dialog', { name: label })
    .getByRole('button', { name: label })
    .click();
  const response = await closed;
  expect(response.status()).toBe(200);
  expect(await response.json()).toMatchObject({
    id,
    status: status.toLowerCase(),
  });
  await expect(summary.getByText(status, { exact: true })).toBeVisible();
  await expect(
    summary.getByRole('button', { name: /^(Confirm|Cancel) order$/ }),
  ).toHaveCount(0);
}

async function checkDailyOrders(
  page: Page,
  createdAt: string,
  counts: [string, string, string, string],
) {
  const date = new Date(createdAt).toLocaleDateString('en-US', {
    timeZone: 'UTC',
    year: 'numeric',
    month: 'short',
    day: 'numeric',
  });
  const daily = page.getByRole('region', { name: 'Daily orders' });
  await daily.getByText('View daily order data').click();
  await expect(
    daily.getByRole('row').filter({ hasText: date }).getByRole('cell'),
  ).toHaveText(counts);
}

async function checkSales(page: Page, total: string, count: string) {
  await expect(
    page.getByRole('region', { name: 'Confirmed sales', exact: true }),
  ).toContainText('Total confirmed sales');
  await expect(
    page
      .getByRole('region', { name: 'Confirmed sales', exact: true })
      .getByRole('definition'),
  ).toHaveText([total, count]);
  if (count === '0')
    await expect(
      page.getByText('No product sales were confirmed in this period.'),
    ).toBeVisible();
}

test('manager signs in, confirms a two-line order and verifies inventory and sales', async ({
  workspace,
}) => {
  const {
    page,
    signIn,
    seed: { north, south, mug, tea },
  } = workspace;
  expect((await page.request.get('/api/v1/users/me')).status()).toBe(401);
  await signIn('manager', '/app/orders/new');
  const store = page.getByLabel('Order store');
  await expect(store.getByRole('option', { name: south.name })).toBeAttached();
  await store.selectOption(north.id);
  await addOrderItem(page, mug);
  await addOrderItem(page, tea);
  await page.getByLabel('Quantity for ' + mug.sku).fill('2');
  const order = await reserve(page, north.id, '$28.90');
  await closeOrder(page, order.id, 'confirm');
  await openStorePage(page, 'Inventory', north.id);
  await checkStock(page, mug, 6, 0, 6);
  await checkStock(page, tea, 11, 0, 11);
  await page.getByLabel('Current store').selectOption(south.id);
  await checkStock(page, tea, 5, 0, 5);

  await openStorePage(page, 'Analytics', north.id);
  await checkSales(page, '$28.90', '1');
  await checkDailyOrders(page, order.createdAt, ['0', '1', '0', '0']);
  const top = page.getByRole('table', { name: 'Top products by units sold' });
  await expect(top.getByRole('rowheader')).toHaveText([mug.name, tea.name]);
  await expect(top.getByRole('cell')).toHaveText([
    mug.sku,
    '2',
    '$24.70',
    tea.sku,
    '1',
    '$4.20',
  ]);
  await page.getByLabel('Current store').selectOption(south.id);
  await checkSales(page, '$0.00', '0');
  await signOut(page);
});

test('cancellation releases a hold without changing on-hand stock or recording a sale', async ({
  workspace,
}) => {
  const {
    page,
    signIn,
    seed: { north, tea },
  } = workspace;
  await signIn('manager', '/app/orders/new');
  await page.getByLabel('Order store').selectOption(north.id);
  await addOrderItem(page, tea);
  await page.getByLabel('Quantity for ' + tea.sku).fill('3');
  const order = await reserve(page, north.id, '$12.60');
  await openStorePage(page, 'Inventory', north.id);
  await checkStock(page, tea, 12, 3, 9);
  await openStorePage(page, 'Analytics', north.id);
  await checkSales(page, '$0.00', '0');
  await checkDailyOrders(page, order.createdAt, ['1', '0', '0', '0']);

  await openStorePage(page, 'Orders', north.id);
  await page.getByRole('link', { name: 'View order ' + order.id }).click();
  await closeOrder(page, order.id, 'cancel');
  await openStorePage(page, 'Inventory', north.id);
  await checkStock(page, tea, 12, 0, 12);
  await openStorePage(page, 'Analytics', north.id);
  await checkSales(page, '$0.00', '0');
  await checkDailyOrders(page, order.createdAt, ['0', '0', '1', '0']);
});

test('insufficient stock rejects the entire cart and preserves the entered quantities', async ({
  workspace,
}) => {
  const {
    page,
    signIn,
    seed: { north, mug, tea },
  } = workspace;
  await signIn('manager', '/app/orders/new');
  await page.getByLabel('Order store').selectOption(north.id);
  await addOrderItem(page, mug);
  await addOrderItem(page, tea);
  const quantity = page.getByLabel('Quantity for ' + tea.sku);
  await quantity.fill('13');
  await expect(
    page.getByText('Requested quantity exceeds this stock check.'),
  ).toBeVisible();
  const rejected = postResponse(page, '/orders');
  await page.getByRole('button', { name: 'Reserve order' }).click();
  const response = await rejected;
  expect(response.status()).toBe(409);
  expect(await response.json()).toMatchObject({ code: 'insufficient-stock' });
  await expect(page.getByRole('alert')).toContainText('Stock conflict.');
  await expect(quantity).toHaveValue('13');
  await expect(page.getByLabel('Quantity for ' + mug.sku)).toHaveValue('1');
  await openStorePage(page, 'Inventory', north.id);
  await checkStock(page, mug, 8, 0, 8);
  await checkStock(page, tea, 12, 0, 12);
  await openStorePage(page, 'Analytics', north.id);
  await expect(
    page.getByText('No orders were created in this period.'),
  ).toBeVisible();
  await checkSales(page, '$0.00', '0');
});

test('associate corrects a cart, recovers a lost response, confirms and cancels separate orders', async ({
  workspace,
}) => {
  const {
    page,
    signIn,
    seed: { north, south, mug, tea },
  } = workspace;
  await signIn('associate', '/app/orders/new');
  const store = page.getByLabel('Order store');
  await store.selectOption(north.id);
  await expect(store.getByRole('option', { name: south.name })).toHaveCount(0);
  await addOrderItem(page, mug);
  await addOrderItem(page, tea);
  const quantity = page.getByLabel('Quantity for ' + tea.sku);
  await quantity.fill('13');
  const submit = page.getByRole('button', { name: 'Reserve order' });
  const rejected = postResponse(page, '/orders');
  await submit.click();
  const shortage = await rejected;
  expect(shortage.status()).toBe(409);
  await expect(page.getByRole('alert')).toContainText('Stock conflict.');
  await quantity.fill('2');

  // Forward the corrected cart to the real API once. Drop only the response after commit.
  let committedId = '';
  let key = '';
  await page.route(
    new URL('/api/v1/orders', page.url()).href,
    async (route) => {
      expect(route.request().method()).toBe('POST');
      key = (await route.request().headerValue('idempotency-key')) ?? '';
      const actual = await route.fetch({ maxRedirects: 0, maxRetries: 0 });
      expect(actual.status()).toBe(201);
      committedId = (await actual.json()).id;
      await actual.dispose();
      await route.abort('connectionreset');
    },
    { times: 1 },
  );
  await submit.click();
  await expect(page.getByRole('alert')).toContainText(
    'could not confirm the order result',
  );
  expect(key).toBeTruthy();
  expect(key).not.toBe(await shortage.request().headerValue('idempotency-key'));
  const retry = postResponse(page, '/orders');
  await page.getByRole('button', { name: 'Retry same submission' }).click();
  const replay = await retry;
  expect(await replay.request().headerValue('idempotency-key')).toBe(key);
  expect(replay.status()).toBe(200);
  expect(await replay.headerValue('Idempotency-Replayed')).toBe('true');
  expect(await replay.json()).toMatchObject({
    id: committedId,
    status: 'reserved',
  });
  await page.getByRole('link', { name: 'View order details' }).click();
  await closeOrder(page, committedId, 'confirm');
  await openStorePage(page, 'Orders', north.id);
  await page.getByRole('link', { name: 'Create order' }).click();
  await store.selectOption(north.id);
  await addOrderItem(page, tea);
  const second = await reserve(page, north.id, '$4.20');
  await closeOrder(page, second.id, 'cancel');
  await openStorePage(page, 'Inventory', north.id);
  await checkStock(page, mug, 7, 0, 7);
  await checkStock(page, tea, 10, 0, 10);
  await expect(page.getByRole('button', { name: 'Adjust stock' })).toHaveCount(
    0,
  );
});

test('viewer cannot receive stock even when submitting the action directly', async ({
  workspace,
}) => {
  const {
    page,
    signIn,
    seed: { north, south, mug },
  } = workspace;
  const account = page.waitForRequest(
    (request) => new URL(request.url()).pathname === '/api/v1/users/me',
  );
  await signIn('viewer', '/app/inventory');
  const store = page.getByLabel('Current store');
  await store.selectOption(north.id);
  await checkStock(page, mug, 8, 0, 8);
  await expect(store.getByRole('option', { name: south.name })).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Adjust stock' })).toHaveCount(
    0,
  );

  // Reuse only this browser's validated viewer session against its own fixed API.
  const authorization = await (await account).headerValue('authorization');
  if (!authorization) throw new Error('Expected a signed-in viewer');
  const options = { headers: { authorization }, maxRedirects: 0 };
  // Transport errors may include request headers. Keep them out of test output.
  function requestFailure(): never {
    throw new Error('Could not reach the isolated inventory API.');
  }
  const denied = await page.request
    .post('/api/v1/inventory/adjustments', {
      ...options,
      data: {
        storeId: north.id,
        productId: mug.id,
        kind: 'receipt',
        quantityDelta: 5,
        reason: 'Viewer receipt attempt',
      },
    })
    .catch(requestFailure);
  expect(denied.status()).toBe(403);
  expect(await denied.json()).toMatchObject({ code: 'forbidden' });
  const balance = await page.request
    .get('/api/v1/stores/' + north.id + '/inventory/' + mug.id, options)
    .catch(requestFailure);
  expect(balance.status()).toBe(200);
  expect(await balance.json()).toMatchObject({
    storeId: north.id,
    productId: mug.id,
    onHand: 8,
    reserved: 0,
    available: 8,
  });
});
