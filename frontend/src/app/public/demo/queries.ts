import { buildDataset, dates } from './fixtures';
import type { Balance, Dataset, Order, Product } from './fixtures';

export const lowStock = (balance: Balance) =>
  balance.available <= balance.threshold;

type Ranking = { product: Product; units: number; sales: number };

function salesReport(orders: readonly Order[]) {
  const byDay = new Map(dates.map((date) => [date, 0]));
  const ranking = new Map<string, Ranking>();
  let sales = 0,
    units = 0,
    confirmed = 0;
  for (const order of orders) {
    if (order.status !== 'CONFIRMED' || !order.closed) continue;
    const date = order.closed.slice(0, 10);
    byDay.set(date, (byDay.get(date) ?? 0) + order.total);
    sales += order.total;
    confirmed++;
    for (const { product, quantity, unitPrice } of order.items) {
      const row = ranking.get(product.id) ?? { product, units: 0, sales: 0 };
      row.units += quantity;
      row.sales += quantity * unitPrice;
      units += quantity;
      ranking.set(product.id, row);
    }
  }
  const top = [...ranking.values()]
    .sort(
      (a, b) =>
        b.units - a.units ||
        b.sales - a.sales ||
        a.product.id.localeCompare(b.product.id),
    )
    .slice(0, 5);
  return {
    sales,
    units,
    confirmed,
    top,
    trend: Array.from(byDay, ([date, value]) => ({ date, value })),
  };
}

export function createDemoReader(data: Dataset) {
  function scope(storeId?: string | null) {
    const store = data.stores.find((row) => row.id === storeId);
    const stores = store ? [store] : data.stores;
    const inventory = data.inventory.filter(
      (row) => !store || row.store.id === store.id,
    );
    const orders = data.orders.filter(
      (row) => !store || row.store.id === store.id,
    );
    const alerts = inventory
      .filter(lowStock)
      .sort(
        (a, b) =>
          a.available - a.threshold - (b.available - b.threshold) ||
          a.store.id.localeCompare(b.store.id) ||
          a.product.id.localeCompare(b.product.id),
      );
    const onHand = inventory.reduce((n, row) => n + row.onHand, 0);
    const reserved = inventory.reduce((n, row) => n + row.reserved, 0);
    return {
      store,
      stores,
      inventory,
      orders,
      alerts,
      onHand,
      reserved,
      available: onHand - reserved,
      reservations: orders.filter((o) => o.status === 'RESERVED').length,
      ...salesReport(orders),
    } as const;
  }
  return { stores: data.stores, products: data.products, scope } as const;
}

export const demo = createDemoReader(buildDataset());
export type Scope = ReturnType<typeof demo.scope>;
