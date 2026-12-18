import { sessionApi } from '@/shared/auth/session';
import type { DashboardOperations } from '@/shared/api/client';

export function salesBounds(anchor: string, days: number) {
  const start = new Date(anchor);
  start.setUTCHours(0, 0, 0, 0);
  start.setUTCDate(start.getUTCDate() - days + 1);
  return { from: start.toISOString(), to: anchor };
}

const groupsOf100 = (ids: string[]) =>
  Array.from({ length: Math.ceil(ids.length / 100) }, (_, index) =>
    ids.slice(index * 100, (index + 1) * 100),
  );

export async function loadSales(
  ids: string[],
  anchor: string,
  days: number,
  signal: AbortSignal,
) {
  const dates = salesBounds(anchor, days);
  let cents = 0n;
  let orders = 0n;
  for (const storeIds of groupsOf100(ids)) {
    const { data } = await sessionApi.getSales(
      { ...dates, storeIds },
      { signal },
    );
    cents += BigInt(data.completedSalesUsd.replace('.', ''));
    orders += BigInt(data.completedOrders);
  }
  return { cents, orders };
}

export async function loadOperations(ids: string[], signal: AbortSignal) {
  const lowStock: DashboardOperations['lowStock'] = [];
  let activeReservations = 0n;
  let hasMoreLowStock = false;
  for (const storeIds of groupsOf100(ids)) {
    const { data } = await sessionApi.getDashboardOperations(storeIds, {
      signal,
    });
    activeReservations += BigInt(data.activeReservations);
    lowStock.push(...data.lowStock);
    hasMoreLowStock ||= data.hasMoreLowStock;
  }
  lowStock.sort(
    (a, b) =>
      a.available - a.reorderThreshold - (b.available - b.reorderThreshold) ||
      a.storeId.localeCompare(b.storeId) ||
      a.productId.localeCompare(b.productId),
  );
  return {
    activeReservations,
    lowStock: lowStock.slice(0, 6),
    hasMoreLowStock: hasMoreLowStock || lowStock.length > 6,
  };
}
