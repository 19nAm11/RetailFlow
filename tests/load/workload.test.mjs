import assert from 'node:assert/strict';
import test from 'node:test';
import {
  profiles,
  requestFor,
  valid,
  selectOperation,
  failureReason,
  soak,
} from './workload.mjs';

test('arrival schedules match the four-route baseline and PERF-01', () => {
  const planned = ({ rates, seconds }) =>
    Object.fromEntries(
      Object.entries(rates).map(([op, rate]) => [op, rate * seconds]),
    );
  assert.deepEqual(planned(profiles.mixed), {
    product: 300,
    inventory: 480,
    create: 180,
    list: 240,
  });
  assert.deepEqual(planned(profiles.perf01), { inventory: 9600, create: 2400 });
  for (const profile of Object.values(profiles)) {
    if (!profile.rates) continue;
    assert.equal(
      Object.values(profile.rates).reduce((a, b) => a + b),
      20,
    );
  }
});

test('the fixed-rate plan has unique keys, distinct lines and adequate stock including warm-up', () => {
  const keys = new Set();
  const held = new Map();
  const stores = new Set();
  for (const phase of ['warmup', 'perf01']) {
    const { seconds, rates } = profiles[phase];
    for (let i = 0; i < seconds * rates.create; i++) {
      const cart = requestFor('create', i, 'run-' + phase);
      assert.match(cart.key, /^[a-z0-9._-]{1,128}$/);
      assert.ok(!keys.has(cart.key));
      keys.add(cart.key);
      stores.add(cart.storeId);
      assert.equal(
        new Set(cart.body.items.map((line) => line.productId)).size,
        2,
      );
      for (const { productId, quantity } of cart.body.items) {
        const n = Number(productId.slice(-12));
        assert.ok(n >= 1 && n <= 1000 && quantity > 0);
        const key = cart.storeId + productId;
        held.set(key, (held.get(key) ?? 0) + quantity);
      }
    }
  }
  assert.equal(stores.size, 10);
  assert.equal(keys.size, 2415);
  assert.ok(Math.max(...held.values()) <= 1000);
});

test('response checks reject wrong inventory arithmetic, SKU and scope', () => {
  const req = requestFor('inventory', 0);
  const balance = {
    storeId: req.storeId,
    productId: req.productId,
    sku: 'SKU-0001',
    onHand: 1000,
    reserved: 3,
    available: 997,
  };
  assert.equal(valid('inventory', req, balance), true);
  for (const patch of [
    { available: 999 },
    { sku: 'SKU-0002' },
    { storeId: 'elsewhere' },
    { reserved: 1001, available: -1 },
  ]) {
    assert.equal(valid('inventory', req, { ...balance, ...patch }), false);
  }
  const product = { id: req.productId, sku: req.sku, name: 'Test item 1' };
  assert.equal(valid('product', req, product), true);
  assert.equal(valid('product', req, { ...product, id: 'wrong' }), false);
});

test('creation validates both price snapshots and the full cart irrespective of line order', () => {
  const cart = requestFor('create', 7, 'example');
  const order = {
    id: 'new',
    storeId: cart.storeId,
    status: 'reserved',
    currency: 'USD',
    totalAmount: 11.39,
    createdAt: '2026-01-01T00:00Z',
    expiresAt: '2026-01-01T00:15Z',
    items: [
      {
        ...cart.body.items[1],
        sku: 'SKU-0138',
        unitPrice: 6.38,
        lineTotal: 6.38,
      },
      {
        ...cart.body.items[0],
        sku: 'SKU-0001',
        unitPrice: 5.01,
        lineTotal: 5.01,
      },
    ],
  };
  assert.equal(valid('create', cart, order), true);
  for (const patch of [
    { status: 'confirmed' },
    { totalAmount: 11.4 },
    { items: order.items.slice(1) },
  ]) {
    assert.equal(valid('create', cart, { ...order, ...patch }), false);
  }
  order.items[0].unitPrice = 6;
  assert.equal(valid('create', cart, order), false);
});

test('a page must contain 25 current-store orders in descending creation order', () => {
  const req = requestFor('list', 0);
  const items = Array.from({ length: 25 }, (_, i) => ({
    id: String(i),
    storeId: req.storeId,
    status: 'confirmed',
    currency: 'USD',
    totalAmount: 5.01,
    createdAt: new Date(Date.UTC(2026, 0, 25 - i)).toISOString(),
  }));
  const page = { items, nextCursor: 'next' };
  assert.equal(valid('list', req, page), true);
  assert.equal(valid('list', req, { items: [], nextCursor: null }), false);
  assert.equal(
    valid('list', req, { ...page, items: items.toReversed() }),
    false,
  );
  items[5].storeId = 'other';
  assert.equal(valid('list', req, page), false);
});

test('VU profiles bound concurrency, hold the peak and ramp down', () => {
  for (const [name, peak, duration] of [
    ['smoke', 2, 15],
    ['load', 10, 60],
    ['stress', 40, 80],
    ['soak', 6, 1800],
  ]) {
    const profile = profiles[name];
    const targets = profile.stages.map((s) => s.target);
    assert.equal(profile.seconds, duration);
    assert.equal(Math.max(...targets), peak);
    assert.equal(targets.at(-1), 0);
    assert.equal(targets[targets.indexOf(peak) + 1], peak);
    assert.ok(profile.stages.every((s) => parseInt(s.duration) > 0));
    assert.ok((peak * 1000) / profile.paceMs <= 80);
  }
  assert.equal(soak(1).seconds, 60);
  assert.equal(soak(45).seconds, 2700);
  for (const invalid of [0, 1.5, 46, NaN]) assert.throws(() => soak(invalid));
});

test('each block mixes read traffic and isolated negative carts without key collisions', () => {
  const keys = new Set();
  const counts = {};
  const holds = new Map();
  // Upper bound for 45 minutes at six users making at most one request/s each.
  for (let i = 0; i < 16200; i++) {
    const { operation, index } = selectOperation(i);
    counts[operation] = (counts[operation] || 0) + 1;
    const req = requestFor(operation, index, 'run');
    if (req.key) {
      assert.ok(!keys.has(req.key));
      keys.add(req.key);
      if (operation === 'shortage') {
        assert.equal(req.body.items[1].quantity, 1001);
        continue;
      }
      for (const line of req.body.items) {
        const key = req.storeId + line.productId;
        holds.set(key, (holds.get(key) || 0) + line.quantity);
      }
    }
  }
  assert.deepEqual(counts, {
    product: 4050,
    inventory: 6480,
    create: 2025,
    list: 3240,
    shortage: 405,
  });
  assert.ok(Math.max(...holds.values()) < 1000);
});

test('only the intended order rejection with the full problem contract is expected', () => {
  const shortage = requestFor('shortage', 0, 'run');
  const problem = {
    status: 409,
    code: 'insufficient-stock',
    type: '/api/v1/problems/insufficient-stock',
  };
  const response = { status: 409, json: () => problem };
  assert.equal(failureReason('shortage', shortage, response), '');
  for (const operation of ['create', 'inventory', 'product', 'list']) {
    assert.equal(
      failureReason(operation, requestFor(operation, 0, 'run'), response),
      'http_409',
    );
  }
  for (const patch of [
    { code: 'idempotency-conflict' },
    { type: 'other' },
    { status: 400 },
  ]) {
    assert.equal(
      failureReason('shortage', shortage, {
        status: 409,
        json: () => ({ ...problem, ...patch }),
      }),
      'wrong_conflict',
    );
  }
  for (const status of [200, 201, 401, 403, 429, 500, 503]) {
    assert.equal(
      failureReason('shortage', shortage, { status }),
      'http_' + status,
    );
  }
  assert.equal(
    failureReason('shortage', shortage, { status: 0, error_code: 1050 }),
    'transport_1050',
  );
  assert.equal(
    failureReason('shortage', shortage, {
      status: 409,
      json: () => JSON.parse('bad'),
    }),
    'body',
  );
});
