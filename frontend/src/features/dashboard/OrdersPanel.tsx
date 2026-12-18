import { Download, Search } from 'lucide-react';
import { useState } from 'react';
import { storeName, useStoreScope } from '@/features/stores/storeScope';
import { Button, SelectField, TextInput } from '@/shared/ui/controls';
import { DataTable } from '@/shared/ui/DataTable';
import { Dialog, DialogClose } from '@/shared/ui/Dialog';
import { Badge, Notice } from '@/shared/ui/feedback';
import { useToast } from '@/shared/ui/useToast';
import { money, orders, orderStatuses, periods } from './data';
import type { Period } from './data';
import styles from './dashboard.module.css';

const statusTone = {
  Confirmed: 'success',
  Reserved: 'warning',
  Cancelled: 'danger',
  Expired: 'neutral',
} as const;

export function OrdersPanel({
  period = 'month',
  overview = false,
}: {
  period?: Period;
  overview?: boolean;
}) {
  const { scope } = useStoreScope();
  const [search, setSearch] = useState('');
  const [status, setStatus] = useState('all');
  const toast = useToast();
  const term = search.trim().toLowerCase();
  const matchingOrders = orders.filter(
    (order) =>
      (scope === 'all' || order.storeId === scope) &&
      order.day >= periods[period].start &&
      (status === 'all' || status === order.status) &&
      `${order.id} ${storeName(order.storeId)}`.toLowerCase().includes(term),
  );

  function exportOrders() {
    const rows = matchingOrders.map(
      (order) =>
        `${order.id},${storeName(order.storeId)},2026-05-${String(order.day).padStart(2, '0')},${order.status},${order.units},${(order.cents / 100).toFixed(2)}`,
    );
    const csv = [
      'Order,Store,Date UTC,Status,Units,Order total USD',
      ...rows,
    ].join('\r\n');
    const url = URL.createObjectURL(
      new Blob([csv], { type: 'text/csv;charset=utf-8' }),
    );
    const link = document.createElement('a');
    link.href = url;
    link.download = 'retailflow-orders.csv';
    link.click();
    window.setTimeout(() => URL.revokeObjectURL(url), 1000);
    toast({ text: 'Your order export is ready.' });
  }

  return (
    <>
      <section
        className={styles.panel}
        id="orders"
        aria-labelledby="orders-title"
      >
        <div className={styles.orderHeader}>
          <div>
            <h2 id="orders-title">Recent orders</h2>
            <p>
              {overview
                ? 'Latest activity in the reporting period'
                : 'Search and filter your latest orders'}
            </p>
          </div>
          <div className={styles.orderControls}>
            <TextInput
              label="Search orders"
              hideLabel
              type="search"
              placeholder="Search orders…"
              icon={<Search size={17} />}
              value={search}
              onChange={(event) => setSearch(event.target.value)}
            />
            <SelectField
              label="Order status"
              hideLabel
              value={status}
              onChange={(event) => setStatus(event.target.value)}
            >
              <option value="all">All statuses</option>
              {orderStatuses.map((value) => (
                <option key={value}>{value}</option>
              ))}
            </SelectField>
            <Dialog
              title="Export orders"
              description={`Download ${matchingOrders.length} matching ${matchingOrders.length === 1 ? 'order' : 'orders'} as a CSV for ${periods[period].label}.`}
              trigger={
                <Button variant="primary">
                  <Download size={17} aria-hidden="true" /> Export orders
                </Button>
              }
            >
              <div className={styles.dialogActions}>
                <DialogClose>
                  <Button>Cancel</Button>
                </DialogClose>
                <DialogClose>
                  <Button
                    variant="primary"
                    disabled={!matchingOrders.length}
                    onClick={exportOrders}
                  >
                    Download CSV
                  </Button>
                </DialogClose>
              </div>
            </Dialog>
          </div>
        </div>
        <DataTable caption="Recent orders">
          <thead>
            <tr>
              <th scope="col">Order ID</th>
              <th scope="col">Store</th>
              <th scope="col">Date (UTC)</th>
              <th scope="col">Status</th>
              <th scope="col" data-align="end">
                Units
              </th>
              <th scope="col" data-align="end">
                Order total
              </th>
            </tr>
          </thead>
          <tbody>
            {matchingOrders.map((order) => (
              <tr key={order.id}>
                <th scope="row" className={styles.orderId}>
                  #{order.id}
                </th>
                <td>{storeName(order.storeId)}</td>
                <td>
                  <time dateTime={`2026-05-${order.day}`}>
                    May {order.day}, 2026
                  </time>
                </td>
                <td>
                  <Badge tone={statusTone[order.status]}>{order.status}</Badge>
                </td>
                <td data-align="end">{order.units}</td>
                <td data-align="end">{money(order.cents / 100)}</td>
              </tr>
            ))}
          </tbody>
        </DataTable>
        {!matchingOrders.length && (
          <div className={styles.empty}>
            <Notice tone="neutral">No orders match your filters.</Notice>
            <Button
              onClick={() => {
                setSearch('');
                setStatus('all');
              }}
            >
              Clear filters
            </Button>
          </div>
        )}
        <div className={styles.tableFooter} role="status" aria-atomic="true">
          {matchingOrders.length}{' '}
          {matchingOrders.length === 1 ? 'order' : 'orders'}
        </div>
      </section>
    </>
  );
}
