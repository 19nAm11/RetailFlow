import { useLayoutEffect, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { Link } from 'react-router';
import { Search } from 'lucide-react';
import { Badge } from '@/shared/ui/feedback';
import { Button, SelectField, TextInput } from '@/shared/ui/controls';
import { DataTable } from '@/shared/ui/DataTable';
import { Dialog } from '@/shared/ui/Dialog';
import { statuses } from './fixtures';
import type { Order, Store } from './fixtures';
import { demo, lowStock } from './queries';
import type { Scope } from './queries';
import { money, scopedPath, timestamp, count } from './display';
import styles from './demo.module.css';

const pageSize = 10;
function Results<T>({
  rows,
  caption,
  columns,
  render,
}: {
  rows: readonly T[];
  caption: string;
  columns: string[];
  render: (item: T) => ReactNode;
}) {
  const [page, setPage] = useState(0);
  const offset = page * pageSize;
  const previous = useRef<HTMLButtonElement>(null);
  const next = useRef<HTMLButtonElement>(null);
  const activated = useRef<HTMLButtonElement | null>(null);
  useLayoutEffect(() => {
    // A button that becomes disabled loses focus. Keep keyboard users in the pager.
    if (activated.current?.disabled) {
      const destination = activated.current === next.current ? previous : next;
      destination.current?.focus();
    }
    activated.current = null;
  }, [page]);
  if (!rows.length)
    return (
      <p className={styles.empty} role="status">
        No matching records. Try another search or filter.
      </p>
    );
  return (
    <>
      <DataTable caption={caption}>
        <thead>
          <tr>
            {columns.map((column) => (
              <th key={column} scope="col">
                {column}
              </th>
            ))}
          </tr>
        </thead>
        <tbody>{rows.slice(offset, offset + pageSize).map(render)}</tbody>
      </DataTable>
      <div className={styles.pagination}>
        <span role="status">
          {offset + 1}–{Math.min(offset + pageSize, rows.length)} of{' '}
          {rows.length}
        </span>
        {rows.length > pageSize && (
          <>
            <Button
              ref={previous}
              disabled={!page}
              onClick={(event) => {
                activated.current = event.currentTarget;
                setPage(page - 1);
              }}
            >
              Previous
            </Button>
            <Button
              ref={next}
              disabled={offset + pageSize >= rows.length}
              onClick={(event) => {
                activated.current = event.currentTarget;
                setPage(page + 1);
              }}
            >
              Next
            </Button>
          </>
        )}
      </div>
    </>
  );
}

function SearchBox({
  label,
  value,
  onChange,
}: {
  label: string;
  value: string;
  onChange: (query: string) => void;
}) {
  return (
    <TextInput
      type="search"
      icon={<Search size={17} />}
      label={label}
      hideLabel
      placeholder={label}
      value={value}
      onChange={(e) => onChange(e.target.value)}
    />
  );
}
const matches = (query: string, ...values: string[]) =>
  values.some((v) => v.toLowerCase().includes(query.trim().toLowerCase()));

function StoreDetails({ store }: { store: Store }) {
  const summary = demo.scope(store.id);
  return (
    <Dialog
      title={store.name}
      description={store.city + ' · ' + store.id + ' · Fictional store'}
      trigger={
        <Button variant="ghost" className={styles.detail}>
          {store.name}
        </Button>
      }
    >
      <dl className={styles.facts}>
        <div>
          <dt>Available units</dt>
          <dd>{count(summary.available)}</dd>
        </div>
        <div>
          <dt>Reserved units</dt>
          <dd>{count(summary.reserved)}</dd>
        </div>
        <div>
          <dt>Active reservations</dt>
          <dd>{summary.reservations}</dd>
        </div>
        <div>
          <dt>Low-stock alerts</dt>
          <dd>{summary.alerts.length}</dd>
        </div>
        <div>
          <dt>Confirmed sales · June 1–14</dt>
          <dd>{money(summary.sales)}</dd>
        </div>
      </dl>
      <Link
        to={scopedPath('inventory', store.id)}
        className={styles.inlineLink}
      >
        View store inventory
      </Link>
    </Dialog>
  );
}

export function Stores() {
  const [query, setQuery] = useState('');
  return (
    <section className={styles.card}>
      <div className={styles.filters}>
        <SearchBox
          label="Search stores, cities or codes"
          value={query}
          onChange={setQuery}
        />
      </div>
      <Results
        key={query}
        caption="Demo stores"
        rows={demo.stores.filter((s) => matches(query, s.name, s.city, s.id))}
        columns={['Store', 'Code', 'City', 'Products', 'Status']}
        render={(s) => (
          <tr key={s.id}>
            <th scope="row">
              <StoreDetails store={s} />
            </th>
            <td>{s.id}</td>
            <td>{s.city}</td>
            <td>{demo.products.length}</td>
            <td>
              <Badge tone="success">Active</Badge>
            </td>
          </tr>
        )}
      />
    </section>
  );
}

export function Products() {
  const [query, setQuery] = useState('');
  const [status, setStatus] = useState('');
  const rows = demo.products.filter(
    (p) =>
      matches(query, p.name, p.sku) &&
      (!status || p.active === (status === 'Active')),
  );
  return (
    <section className={styles.card}>
      <div className={styles.filters}>
        <SearchBox
          label="Search products or SKU"
          value={query}
          onChange={setQuery}
        />
        <SelectField
          label="Product status"
          hideLabel
          value={status}
          onChange={(e) => setStatus(e.target.value)}
        >
          <option value="">All statuses</option>
          <option>Active</option>
          <option>Inactive</option>
        </SelectField>
      </div>
      <Results
        key={JSON.stringify([query, status])}
        caption="Demo products"
        columns={['Product', 'SKU', 'Current price', 'Status']}
        rows={rows}
        render={(p) => (
          <tr key={p.id}>
            <th scope="row">{p.name}</th>
            <td>{p.sku}</td>
            <td>{money(p.price)}</td>
            <td>
              <Badge tone={p.active ? 'success' : 'neutral'}>
                {p.active ? 'Active' : 'Inactive'}
              </Badge>
            </td>
          </tr>
        )}
      />
    </section>
  );
}

export function Inventory({ scope }: { scope: Scope }) {
  const [query, setQuery] = useState('');
  const [low, setLow] = useState(false);
  const rows = (low ? scope.alerts : scope.inventory).filter((b) =>
    matches(query, b.product.sku, b.product.name),
  );
  return (
    <section className={styles.card}>
      <div className={styles.filters}>
        <SearchBox
          label="Search inventory or SKU"
          value={query}
          onChange={setQuery}
        />
        <SelectField
          label="Stock status"
          hideLabel
          value={low ? 'low' : ''}
          onChange={(e) => setLow(e.target.value === 'low')}
        >
          <option value="">All stock</option>
          <option value="low">Low stock ({scope.alerts.length})</option>
        </SelectField>
      </div>
      <Results
        key={JSON.stringify([scope.store?.id, query, low])}
        caption="Demo inventory"
        rows={rows}
        columns={[
          'Product',
          'Store',
          'On hand',
          'Reserved',
          'Available',
          'Threshold',
          'Status',
        ]}
        render={(b) => (
          <tr key={b.store.id + b.product.id}>
            <th scope="row">
              {b.product.name}
              <small className={styles.sub}>{b.product.sku}</small>
            </th>
            <td>{b.store.name}</td>
            <td>{b.onHand}</td>
            <td>{b.reserved}</td>
            <td>
              <strong>{b.available}</strong>
            </td>
            <td>{b.threshold}</td>
            <td>
              <Badge tone={lowStock(b) ? 'warning' : 'success'}>
                {lowStock(b) ? 'Low stock' : 'Above threshold'}
              </Badge>
            </td>
          </tr>
        )}
      />
    </section>
  );
}

const labels = {
  RESERVED: 'Reserved',
  CONFIRMED: 'Confirmed',
  CANCELLED: 'Cancelled',
  EXPIRED: 'Expired',
};
const tones = {
  RESERVED: 'info',
  CONFIRMED: 'success',
  CANCELLED: 'danger',
  EXPIRED: 'neutral',
} as const;

function OrderDetails({ order }: { order: Order }) {
  return (
    <Dialog
      title={'Order ' + order.id}
      description={
        order.store.name + ' · ' + labels[order.status] + ' · Fictional order'
      }
      trigger={
        <Button variant="ghost" className={styles.detail}>
          {order.id}
        </Button>
      }
    >
      <dl className={styles.facts}>
        <div>
          <dt>Created</dt>
          <dd>{timestamp(order.created)}</dd>
        </div>
        <div>
          <dt>Hold deadline</dt>
          <dd>{timestamp(order.expires)}</dd>
        </div>
        {order.closed && (
          <div>
            <dt>Closed</dt>
            <dd>{timestamp(order.closed)}</dd>
          </div>
        )}
      </dl>
      <h3 className={styles.detailTitle}>Historical unit prices</h3>
      <ul className={styles.items}>
        {order.items.map((line) => (
          <li key={line.product.id}>
            <div>
              {line.product.name}
              <small className={styles.sub}>
                {line.product.sku} · {line.quantity} × {money(line.unitPrice)}
              </small>
            </div>
            <strong>{money(line.quantity * line.unitPrice)}</strong>
          </li>
        ))}
      </ul>
      <div className={styles.total}>
        Order total <strong>{money(order.total)}</strong>
      </div>
    </Dialog>
  );
}

export function OrderRow({
  order,
  recent = false,
}: {
  order: Order;
  recent?: boolean;
}) {
  return (
    <tr>
      <th scope="row">
        <OrderDetails order={order} />
      </th>
      <td>{order.store.name}</td>
      {!recent && <td>{timestamp(order.created)}</td>}
      <td>
        <Badge tone={tones[order.status]}>{labels[order.status]}</Badge>
      </td>
      <td>{money(order.total)}</td>
    </tr>
  );
}

export function Orders({ scope }: { scope: Scope }) {
  const [status, setStatus] = useState('');
  const [query, setQuery] = useState('');
  const rows = scope.orders.filter(
    (o) => (!status || o.status === status) && matches(query, o.id),
  );
  return (
    <section className={styles.card}>
      <div className={styles.filters}>
        <SearchBox label="Search order ID" value={query} onChange={setQuery} />
        <SelectField
          label="Order status"
          hideLabel
          value={status}
          onChange={(e) => setStatus(e.target.value)}
        >
          <option value="">All statuses</option>
          {statuses.map((s) => (
            <option key={s} value={s}>
              {labels[s]}
            </option>
          ))}
        </SelectField>
      </div>
      <Results
        key={JSON.stringify([scope.store?.id, status, query])}
        caption="Demo orders"
        rows={rows}
        columns={['Order', 'Store', 'Created', 'Status', 'Total']}
        render={(o) => <OrderRow order={o} key={o.id} />}
      />
    </section>
  );
}
