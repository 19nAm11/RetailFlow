// Keep the fixed-arrival baselines independent of the paced, closed VU model.
const retail = { product: 5, inventory: 8, create: 3, list: 4 };
const cycle = [
  'product',
  'inventory',
  'create',
  'list',
  'inventory',
  'product',
  'inventory',
  'create',
  'list',
  'inventory',
  'product',
  'inventory',
  'list',
  'create',
  'inventory',
  'product',
  'inventory',
  'product',
  'list',
  'inventory',
];
const sequence = [...cycle, ...cycle];
sequence[7] = 'shortage';
const slots = {};
const plan = sequence.map((operation) => {
  const ordinal = slots[operation] || 0;
  slots[operation] = ordinal + 1;
  return { operation, ordinal };
});

export function selectOperation(index) {
  const { operation, ordinal } = plan[index % plan.length];
  return {
    operation,
    index: Math.floor(index / plan.length) * slots[operation] + ordinal,
  };
}

function ramp(paceMs, steps) {
  const stages = steps.map(([seconds, target]) => ({
    duration: seconds + 's',
    target,
  }));
  return {
    paceMs,
    stages,
    seconds: steps.reduce((sum, [duration]) => sum + duration, 0),
    peak: Math.max(...stages.map((stage) => stage.target)),
    operations: Object.keys(slots),
  };
}

export function soak(minutes) {
  if (!Number.isInteger(minutes) || minutes < 1 || minutes > 45)
    throw new Error('Soak must be 1–45 minutes');
  const transition = Math.min(30, minutes * 5);
  return ramp(1000, [
    [transition, 6],
    [60 * minutes - 2 * transition, 6],
    [transition, 0],
  ]);
}

export const profiles = {
  warmup: { seconds: 5, rates: retail },
  smoke: ramp(400, [
    [4, 2],
    [8, 2],
    [3, 0],
  ]),
  load: ramp(500, [
    [10, 5],
    [10, 10],
    [30, 10],
    [10, 0],
  ]),
  stress: ramp(500, [
    [10, 10],
    [10, 20],
    [15, 40],
    [20, 40],
    [10, 10],
    [10, 10],
    [5, 0],
  ]),
  soak: soak(30),
  mixed: { seconds: 60, rates: retail },
  perf01: { seconds: 600, rates: { inventory: 16, create: 4 } },
};

const id = (kind, n) =>
  kind + '0000000-0000-4000-8000-' + String(n).padStart(12, '0');
const sku = (n) => 'SKU-' + String(n).padStart(4, '0');
const offsets = { product: 1, inventory: 0, create: 3, list: 7 };

export function requestFor(operation, i, run) {
  if (operation === 'shortage') {
    const req = requestFor('create', i, run + '-short');
    // One line is valid, the other exceeds even the initial physical balance.
    req.body.items[1].quantity = 1001;
    return req;
  }
  const store = (i + offsets[operation]) % 10;
  const storeId = id(1, store + 1);
  // Coprime stride per store. One in five reads revisits the 20 popular SKUs.
  const slot = Math.floor(i / 10);
  const hot = operation !== 'create' && slot % 5 === 0;
  const n =
    1 + (hot ? (slot / 5 + store) % 20 : (slot * 37 + store * 101) % 1000);
  const second = 1 + ((n + 136) % 1000);
  const productId = id(2, n);
  const prefix = '/stores/' + storeId;
  const target = { storeId, productId, sku: sku(n) };
  switch (operation) {
    case 'product':
      return { ...target, path: prefix + '/products/' + productId };
    case 'inventory':
      return { ...target, path: prefix + '/inventory/' + productId };
    case 'list':
      return {
        ...target,
        path: '/orders?storeId=' + storeId + '&limit=25&sort=-createdAt',
      };
    case 'create': {
      const quantity = 1 + (slot % 3);
      const items = [
        { productId, quantity },
        { productId: id(2, second), quantity: 1 },
      ];
      return {
        ...target,
        path: '/orders',
        key: run + '-' + i,
        body: { storeId, items },
        totalCents: (500 + n) * quantity + 500 + second,
      };
    }
    default:
      throw new Error('Unknown operation');
  }
}

// Empty result means the operation returned its exact expected outcome.
export function failureReason(operation, req, response) {
  const { status } = response;
  if (!status) return 'transport_' + (response.error_code || 'unknown');
  const expected =
    operation === 'shortage' ? 409 : operation === 'create' ? 201 : 200;
  if (status !== expected) return 'http_' + status;
  try {
    const body = response.json();
    if (operation === 'shortage') {
      return body?.code === 'insufficient-stock' &&
        body.status === 409 &&
        body.type === '/api/v1/problems/insufficient-stock'
        ? ''
        : 'wrong_conflict';
    }
    return valid(operation, req, body) ? '' : 'body';
  } catch {
    return 'body';
  }
}

function cents(value) {
  if (typeof value !== 'number') return -1;
  const [units, fraction = ''] = String(value).split('.');
  return fraction.length <= 2 ? Number(units + fraction.padEnd(2, '0')) : -1;
}

export function valid(operation, req, body) {
  if (!body) return false;
  switch (operation) {
    case 'product':
      return (
        body.id === req.productId &&
        body.sku === req.sku &&
        typeof body.name === 'string' &&
        body.name.length > 0
      );
    case 'inventory':
      return (
        body.storeId === req.storeId &&
        body.productId === req.productId &&
        body.sku === req.sku &&
        body.onHand === 1000 &&
        Number.isInteger(body.reserved) &&
        body.reserved >= 0 &&
        body.available === body.onHand - body.reserved &&
        body.available >= 0
      );
    case 'list':
      return (
        Array.isArray(body.items) &&
        body.items.length === 25 &&
        !!body.nextCursor &&
        body.items.every(
          (row, i) =>
            row?.storeId === req.storeId &&
            !!row.id &&
            row.currency === 'USD' &&
            ['reserved', 'confirmed', 'cancelled'].includes(row.status) &&
            cents(row.totalAmount) > 0 &&
            Number.isFinite(Date.parse(row.createdAt)) &&
            (!i ||
              Date.parse(row.createdAt) <=
                Date.parse(body.items[i - 1].createdAt)),
        )
      );
    case 'create':
      return (
        !!body.id &&
        body.storeId === req.storeId &&
        body.status === 'reserved' &&
        Date.parse(body.expiresAt) > Date.parse(body.createdAt) &&
        body.currency === 'USD' &&
        cents(body.totalAmount) === req.totalCents &&
        Array.isArray(body.items) &&
        body.items.length === 2 &&
        req.body.items.every((line) => {
          const n = Number(line.productId.slice(-12));
          return body.items.some(
            (row) =>
              row?.productId === line.productId &&
              row.quantity === line.quantity &&
              row.sku === sku(n) &&
              cents(row.unitPrice) === 500 + n &&
              cents(row.lineTotal) === (500 + n) * line.quantity,
          );
        })
      );
    default:
      return false;
  }
}
