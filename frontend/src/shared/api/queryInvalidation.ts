import type { QueryClient, QueryKey } from '@tanstack/react-query';

const inventoryReads = [
  ['inventory'],
  ['dashboard', 'operations'],
  ['analytics', 'low-stock'],
] satisfies QueryKey[];

const catalogReads = [
  ['catalog'],
  ['inventory-product-picker'],
  ['movement-product-filter'],
  ...inventoryReads,
  ['analytics', 'top-products'],
] satisfies QueryKey[];

const orderReads = [
  ['orders', 'list'],
  ['inventory'],
  ['dashboard'],
  ['analytics'],
] satisfies QueryKey[];

const storeReads = [
  ['stores', 'directory'],
  ['stores', 'accessible'],
  ['catalog'],
  ['inventory-product-picker'],
  ['movement-product-filter'],
  ['inventory'],
  ['orders'],
  ['dashboard'],
  ['analytics'],
] satisfies QueryKey[];

const dependentReads = {
  inventory: inventoryReads,
  product: catalogReads,
  order: orderReads,
  store: storeReads,
};

export function invalidateAffectedReads(
  client: QueryClient,
  resource: keyof typeof dependentReads,
  orderId?: string,
) {
  const keys: QueryKey[] = [...dependentReads[resource]];
  if (resource === 'order' && orderId) {
    keys.push(['orders', 'details', orderId], ['orders', 'events', orderId]);
  }
  return Promise.all(
    keys.map((queryKey) => client.invalidateQueries({ queryKey })),
  );
}
