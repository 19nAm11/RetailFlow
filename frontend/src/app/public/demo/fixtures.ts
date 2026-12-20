export const snapshot = '2026-06-14T18:00:00.000Z';
export const dates = Object.freeze(
  Array.from(
    { length: 14 },
    (_, i) => '2026-06-' + String(i + 1).padStart(2, '0'),
  ),
);

export type Store = Readonly<{ id: string; name: string; city: string }>;
export type Product = Readonly<{
  id: string;
  sku: string;
  name: string;
  price: number;
  active: boolean;
}>;
export type Line = Readonly<{
  product: Product;
  quantity: number;
  unitPrice: number;
}>;
export const statuses = [
  'RESERVED',
  'CONFIRMED',
  'CANCELLED',
  'EXPIRED',
] as const;
export type Order = Readonly<{
  id: string;
  store: Store;
  created: string;
  expires: string;
  closed: string | null;
  status: (typeof statuses)[number];
  items: readonly Line[];
  total: number;
}>;
export type Balance = Readonly<{
  store: Store;
  product: Product;
  opening: number;
  onHand: number;
  reserved: number;
  available: number;
  threshold: number;
}>;
export type Dataset = Readonly<{
  stores: readonly Store[];
  products: readonly Product[];
  orders: readonly Order[];
  inventory: readonly Balance[];
}>;

const locations: readonly Store[] = [
  { id: 'DT01', name: 'Downtown Market', city: 'Alder Bay' },
  { id: 'LS02', name: 'Lakeside Plaza', city: 'Birchwater' },
  { id: 'WH03', name: 'West Hill', city: 'Alder Bay' },
  { id: 'NP04', name: 'North Point', city: 'Foxmere' },
  { id: 'RS05', name: 'Riverside', city: 'Silvershore' },
];
const colors = [
  'Indigo',
  'Sage',
  'Clay',
  'Slate',
  'Ivory',
  'Amber',
  'Ocean',
  'Cocoa',
  'Olive',
  'Rose',
];
const assortment = [
  ['Canvas tote', 2400],
  ['Linen shirt', 4995],
  ['Trail bottle', 1850],
  ['Field jacket', 11900],
  ['Cotton cap', 2250],
  ['Travel mug', 1695],
  ['Weekender bag', 8900],
  ['Knit scarf', 3200],
  ['Pocket notebook', 950],
  ['Beach towel', 2750],
] as const;

function catalog(): Product[] {
  return colors.flatMap((color, c) =>
    assortment.map(([name, price], p) => {
      const number = c * assortment.length + p + 1;
      return {
        id: 'P' + number,
        sku: 'RF-' + String(number).padStart(4, '0'),
        name: name + ' · ' + color,
        price,
        active: number <= 95,
      };
    }),
  );
}

function orderHistory(products: readonly Product[]): Order[] {
  const active = products.filter((p) => p.active);
  const orders: Order[] = [];
  for (const [day, date] of dates.entries()) {
    for (const [s, store] of locations.entries()) {
      const count = 5 + ((day * 3 + s * 2) % 5);
      function add(minute: number, status: Order['status']) {
        const n = orders.length;
        const created = Date.parse(date + 'T00:00:00Z') + minute * 60000;
        const after = (minutes: number) =>
          new Date(created + minutes * 60000).toISOString();
        // A June 8 price change makes historical prices visible in order details.
        const items = Array.from({ length: 1 + (n % 3) }, (_, i) => {
          const product = active[(n * 17 + i * 11 + s * 3) % active.length]!;
          return {
            product,
            quantity: 1 + ((n + i * 2 + day) % 4),
            unitPrice: product.price - (day < 7 ? 150 : 0),
          };
        });
        orders.push({
          id: 'RF-' + (10001 + n),
          store,
          created: after(0),
          expires: after(15),
          closed:
            status === 'RESERVED' ? null : after(status === 'EXPIRED' ? 15 : 4),
          status,
          items,
          total: items.reduce(
            (sum, line) => sum + line.quantity * line.unitPrice,
            0,
          ),
        });
      }
      for (let j = 0; j < count; j++) {
        const outcome = (day + s + j) % 7;
        add(
          540 + j * 51 + s * 3,
          outcome === 0 ? 'CANCELLED' : outcome === 1 ? 'EXPIRED' : 'CONFIRMED',
        );
      }
      if (day === dates.length - 1) {
        add(1067 + s, 'RESERVED');
        add(1071 + s, s === 2 ? 'CANCELLED' : 'CONFIRMED');
        add(1079 - s, 'RESERVED');
      }
    }
  }
  return orders.sort(
    (a, b) => b.created.localeCompare(a.created) || a.id.localeCompare(b.id),
  );
}

function balances(
  products: readonly Product[],
  orders: readonly Order[],
): Balance[] {
  // Every order starts with a hold. A sale leaves those units unavailable,
  // while cancellation and expiry return them to the shelf.
  const events = orders
    .flatMap((order) => [
      { time: order.created, order, release: false },
      ...(order.closed &&
      (order.status === 'CANCELLED' || order.status === 'EXPIRED')
        ? [{ time: order.closed, order, release: true }]
        : []),
    ])
    .sort(
      (a, b) =>
        a.time.localeCompare(b.time) || Number(a.release) - Number(b.release),
    );
  const demand = new Map<
    string,
    { used: number; peak: number; reserved: number }
  >();
  for (const { order, release } of events) {
    for (const line of order.items) {
      const key = order.store.id + line.product.id;
      const row = demand.get(key) ?? { used: 0, peak: 0, reserved: 0 };
      row.used += release ? -line.quantity : line.quantity;
      row.peak = Math.max(row.used, row.peak);
      if (order.status === 'RESERVED') row.reserved += line.quantity;
      demand.set(key, row);
    }
  }
  return locations.flatMap((store, s) =>
    products.map((product, p) => {
      const key = store.id + product.id;
      const { used, peak, reserved } = demand.get(key) ?? {
        used: 0,
        peak: 0,
        reserved: 0,
      };
      const opening = Math.max(peak, used + ((p * 29 + s * 13) % 71));
      const onHand = opening - used + reserved;
      return {
        store,
        product,
        opening,
        onHand,
        reserved,
        available: onHand - reserved,
        threshold: 5 + (p % 6),
      };
    }),
  );
}

function freeze<T>(value: T): T {
  if (value && typeof value === 'object' && !Object.isFrozen(value)) {
    Object.freeze(value);
    for (const child of Object.values(value)) freeze(child);
  }
  return value;
}

export function buildDataset(): Dataset {
  const products = catalog();
  const orders = orderHistory(products);
  return freeze({
    stores: locations,
    products,
    orders,
    inventory: balances(products, orders),
  });
}
