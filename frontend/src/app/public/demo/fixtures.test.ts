import { describe, it, expect } from 'vitest';
import { buildDataset, snapshot, statuses } from './fixtures';
import { createDemoReader } from './queries';

const data = buildDataset();
const reader = createDemoReader(data);
describe('anonymous demo snapshot', () => {
  it('is deterministic, frozen and covers every store/product pair', () => {
    expect(buildDataset()).toEqual(data);
    expect(data.stores).toHaveLength(5);
    expect(data.products).toHaveLength(100);
    expect(data.inventory).toHaveLength(500);
    for (const records of [data.stores, data.products, data.orders]) {
      expect(new Set(records.map((row) => row.id)).size).toBe(records.length);
    }
    expect(new Set(data.products.map((p) => p.sku)).size).toBe(100);
    expect(
      new Set(data.inventory.map((b) => b.store.id + b.product.id)).size,
    ).toBe(500);
    expect(data.products.some((p) => !p.active)).toBe(true);
    expect(Object.isFrozen(data.orders[0]!.items[0])).toBe(true);
    expect(Object.isFrozen(data.inventory[0])).toBe(true);
  });

  it('links every line and preserves the creation price and lifecycle', () => {
    for (const order of data.orders) {
      expect(data.stores).toContain(order.store);
      expect(order.created < snapshot).toBe(true);
      expect(Date.parse(order.expires) - Date.parse(order.created)).toBe(
        900000,
      );
      if (order.status === 'RESERVED') {
        expect(order.closed).toBeNull();
        expect(order.expires > snapshot).toBe(true);
      } else {
        expect(order.closed! > order.created && order.closed! <= snapshot).toBe(
          true,
        );
        expect(order.closed! >= order.expires).toBe(order.status === 'EXPIRED');
      }
      expect(order.items.length).toBeGreaterThan(0);
      expect(new Set(order.items.map((i) => i.product.id)).size).toBe(
        order.items.length,
      );
      let amount = 0;
      for (const line of order.items) {
        expect(data.products).toContain(line.product);
        expect(line.product.active).toBe(true);
        expect(line.quantity > 0 && Number.isInteger(line.quantity)).toBe(true);
        expect(line.unitPrice).toBe(
          line.product.price - (order.created < '2026-06-08' ? 150 : 0),
        );
        expect(Number.isSafeInteger(line.unitPrice) && line.unitPrice > 0).toBe(
          true,
        );
        amount += line.unitPrice * line.quantity;
      }
      expect(order.total).toBe(amount);
    }
  });

  it('reconciles every store balance with holds and confirmed sales only', () => {
    for (const b of data.inventory) {
      expect(data.stores).toContain(b.store);
      expect(data.products).toContain(b.product);
      const lines = data.orders.filter(
        (order) => order.store.id === b.store.id,
      );
      const units = (status: string) =>
        lines
          .filter((o) => o.status === status)
          .flatMap((o) => o.items)
          .filter((i) => i.product.id === b.product.id)
          .reduce((n, i) => n + i.quantity, 0);
      expect(b.reserved).toBe(units('RESERVED'));
      expect(b.onHand).toBe(b.opening - units('CONFIRMED'));
      expect(b.available).toBe(b.onHand - b.reserved);
      expect(
        [b.threshold, b.reserved, b.available, b.onHand].every(
          (n) => Number.isInteger(n) && n >= 0,
        ),
      ).toBe(true);
    }
  });

  it('can fulfill every historical hold even before cancellation or expiry', () => {
    for (const b of data.inventory) {
      const history = data.orders
        .filter((order) => order.store === b.store)
        .flatMap((order) =>
          order.items
            .filter((item) => item.product === b.product)
            .map((item) => ({ order, quantity: item.quantity })),
        );
      for (const {
        order: { created },
      } of history) {
        let physical = b.opening,
          held = 0;
        for (const { order, quantity } of history) {
          if (order.created > created) continue;
          if (!order.closed || order.closed >= created) held += quantity;
          else if (order.status === 'CONFIRMED') physical -= quantity;
        }
        expect(
          physical - held,
          b.store.id + ' ' + b.product.id + ' ' + created,
        ).toBeGreaterThanOrEqual(0);
      }
    }
  });

  it('matches the fixed all-store totals and ignores unknown store IDs', () => {
    const scope = reader.scope();
    expect(scope).toMatchObject({
      confirmed: 354,
      sales: 6701465,
      reservations: 10,
      available: 17496,
      reserved: 55,
    });
    expect(scope.alerts).toHaveLength(59);
    expect(reader.scope('unknown').sales).toBe(scope.sales);
    expect(scope.alerts.some((b) => b.available === b.threshold)).toBe(true);
  });

  for (const store of data.stores)
    it(
      'rebuilds sales, daily trend and product ranking for ' + store.id,
      () => {
        const report = reader.scope(store.id);
        const orders = data.orders.filter(
          (order) => order.store.id === store.id,
        );
        expect(new Set(orders.map((o) => o.status))).toEqual(new Set(statuses));
        expect(report.orders).toEqual(orders);
        expect(report.inventory).toHaveLength(100);
        const confirmed = orders.filter((o) => o.status === 'CONFIRMED');
        const lines = confirmed.flatMap((o) => o.items);
        expect(report.confirmed).toBe(confirmed.length);
        expect(report.sales).toBe(
          lines.reduce((n, i) => n + i.quantity * i.unitPrice, 0),
        );
        expect(report.units).toBe(lines.reduce((n, i) => n + i.quantity, 0));
        expect(report.trend).toHaveLength(14);
        for (const day of report.trend) {
          expect(day.value).toBe(
            confirmed
              .filter((o) => o.closed?.startsWith(day.date))
              .reduce((a, o) => a + o.total, 0),
          );
        }
        const byProduct = data.products.map((product) => {
          const matches = lines.filter((line) => line.product === product);
          return {
            product,
            units: matches.reduce((a, line) => a + line.quantity, 0),
            sales: matches.reduce(
              (a, line) => a + line.quantity * line.unitPrice,
              0,
            ),
          };
        });
        expect(report.top).toEqual(
          byProduct
            .sort(
              (a, b) =>
                b.units - a.units ||
                b.sales - a.sales ||
                a.product.id.localeCompare(b.product.id),
            )
            .slice(0, 5),
        );
      },
    );
});
