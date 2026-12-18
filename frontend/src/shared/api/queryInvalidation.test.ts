import { QueryClient } from '@tanstack/react-query';
import { describe, expect, it } from 'vitest';
import { invalidateAffectedReads } from './queryInvalidation';

const keys = {
  stores: ['stores', 'directory', '', 'active'],
  accessible: ['stores', 'accessible'],
  catalog: ['catalog', 'actor', 'admin', ''],
  picker: ['inventory-product-picker', 'north', '', true],
  productFilter: ['movement-product-filter', 'north', 'product'],
  balances: ['inventory', 'balances', 'actor', 'north', ''],
  movements: ['inventory', 'movements', 'actor', {}],
  cart: ['inventory', 'order-stock', 'north', 'product'],
  orders: ['orders', 'list', {}, ['north']],
  orderDetail: ['orders', 'details', 'order'],
  orderEvents: ['orders', 'events', 'order'],
  otherOrder: ['orders', 'details', 'different'],
  sales: ['dashboard', 'sales', ['north']],
  operations: ['dashboard', 'operations', ['north']],
  recent: ['dashboard', 'recent', ['north']],
  dailySales: ['analytics', 'daily-sales', ['north']],
  dailyOrders: ['analytics', 'daily-orders', ['north']],
  top: ['analytics', 'top-products', ['north']],
  lowStock: ['analytics', 'low-stock', 'north'],
} as const;

describe('mutation-dependent screen caches', () => {
  it.each([
    [
      'product',
      [
        'catalog',
        'picker',
        'productFilter',
        'balances',
        'movements',
        'cart',
        'operations',
        'top',
        'lowStock',
      ],
    ],
    ['inventory', ['balances', 'movements', 'cart', 'operations', 'lowStock']],
    [
      'order',
      [
        'balances',
        'movements',
        'cart',
        'orders',
        'orderDetail',
        'orderEvents',
        'sales',
        'operations',
        'recent',
        'dailySales',
        'dailyOrders',
        'top',
        'lowStock',
      ],
    ],
    ['store', Object.keys(keys)],
  ] as const)(
    'invalidates every %s dependency while preserving unrelated caches',
    async (resource, expected) => {
      const client = new QueryClient();
      for (const key of Object.values(keys)) client.setQueryData(key, {});
      await invalidateAffectedReads(
        client,
        resource,
        resource === 'order' ? 'order' : undefined,
      );
      for (const [name, key] of Object.entries(keys)) {
        expect(client.getQueryState(key)?.isInvalidated, name).toBe(
          (expected as readonly string[]).includes(name),
        );
      }
      client.clear();
    },
  );
});
