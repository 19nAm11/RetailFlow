import { useState } from 'react';
import {
  BarChart3,
  Boxes,
  ChevronDown,
  CircleDollarSign,
  ClipboardList,
  Clock3,
  LayoutDashboard,
  PackageOpen,
  ShoppingBag,
  Store,
} from 'lucide-react';
import { Badge } from '@/shared/ui/feedback';
import { DataTable } from '@/shared/ui/DataTable';
import { Wordmark } from './PublicLayout';
import site from './public.module.css';
import styles from './preview.module.css';

const views = [
  [LayoutDashboard, 'Dashboard'],
  [Boxes, 'Inventory'],
  [ClipboardList, 'Orders'],
  [BarChart3, 'Analytics'],
] as const;
const products = [
  'Canvas tote',
  'Linen shirt',
  'Trail bottle',
  'Field jacket',
  'Cotton cap',
];
const stores = [
  {
    name: 'Downtown Store',
    sales: [2120, 3650, 2820, 4700, 3980, 5420, 4810],
    counts: [28, 42, 35, 53, 46, 64, 60],
    stock: [
      [12, 3, 10],
      [32, 5, 8],
      [18, 4, 5],
      [7, 2, 5],
      [26, 3, 5],
    ],
    orders: [
      ['#1048', 'Confirmed', '$124.00'],
      ['#1047', 'Reserved', '$72.00'],
      ['#1046', 'Confirmed', '$238.00'],
      ['#1045', 'Cancelled', '$48.00'],
      ['#1044', 'Expired', '$95.00'],
    ],
    holds: 12,
  },
  {
    name: 'Lakeside Store',
    sales: [3250, 2150, 4060, 3370, 4860, 3890, 5180],
    counts: [39, 25, 48, 38, 62, 50, 64],
    stock: [
      [24, 2, 10],
      [15, 3, 8],
      [8, 5, 5],
      [13, 1, 6],
      [19, 2, 5],
    ],
    orders: [
      ['#2081', 'Reserved', '$48.00'],
      ['#2080', 'Confirmed', '$145.00'],
      ['#2079', 'Cancelled', '$95.00'],
      ['#2078', 'Expired', '$54.00'],
      ['#2077', 'Confirmed', '$81.00'],
    ],
    holds: 8,
  },
] as const;
type Sample = (typeof stores)[number];
type View = (typeof views)[number][1];
const tones = {
  Confirmed: 'success',
  Reserved: 'info',
  Cancelled: 'danger',
  Expired: 'neutral',
} as const;
const days = ['Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat', 'Sun'];
const sum = (numbers: readonly number[]) => numbers.reduce((a, b) => a + b, 0);
const usd = (amount: number) => '$' + amount.toLocaleString('en-US');
const isLowStock = ([onHand, reserved, threshold]: Sample['stock'][number]) =>
  onHand - reserved <= threshold;

function Chart({
  values,
  orders = false,
}: {
  values: readonly number[];
  orders?: boolean;
}) {
  const title = orders ? 'Confirmed orders' : 'Confirmed sales';
  const max = orders ? 80 : 6000;
  const points = values.map((v, i) => ({
    x: 10 + i * 70,
    y: 148 - (140 * v) / max,
  }));
  const line = points
    .map(({ x, y }, i) =>
      i === 0
        ? `M${x} ${y}`
        : `C${x - 38} ${points[i - 1]!.y} ${x - 32} ${y} ${x} ${y}`,
    )
    .join(' ');
  const label = (v: number) => (orders ? String(v) : usd(v));
  return (
    <figure className={styles.panel}>
      <figcaption>
        {title}
        <span>Mon – Sun</span>
      </figcaption>
      <div
        className={styles.plot}
        role="img"
        aria-label={
          title +
          ' by day. ' +
          values.map((v, i) => days[i] + ' ' + label(v)).join(', ')
        }
      >
        <div>
          {[4, 3, 2, 1, 0].map((n) => (
            <span key={n}>{label((n * max) / 4)}</span>
          ))}
        </div>
        <svg
          viewBox="0 0 440 156"
          preserveAspectRatio="none"
          aria-hidden="true"
        >
          <defs>
            <linearGradient id="sales-fill" x1="0" x2="0" y1="0" y2="1">
              <stop stopColor="#8057ff" stopOpacity=".29" />
              <stop offset="1" stopColor="#8057ff" stopOpacity=".01" />
            </linearGradient>
          </defs>
          {[8, 43, 78, 113, 148].map((y) => (
            <path
              key={y}
              d={`M0 ${y}h440`}
              stroke="#e6e7ef"
              strokeDasharray="4 4"
            />
          ))}
          {orders ? (
            points.map(({ x, y }) => (
              <rect
                key={x}
                x={x - 10}
                y={y}
                width="20"
                height={148 - y}
                rx="4"
                fill="#4272db"
              />
            ))
          ) : (
            <>
              <path d={line + ' V148 H10 Z'} fill="url(#sales-fill)" />
              <path
                d={line}
                fill="none"
                stroke="var(--accent)"
                strokeWidth="3"
                vectorEffect="non-scaling-stroke"
              />
              {points.map(({ x, y }) => (
                <circle
                  key={x}
                  cx={x}
                  cy={y}
                  r="4"
                  fill="white"
                  stroke="var(--accent)"
                  strokeWidth="2"
                />
              ))}
            </>
          )}
        </svg>
        <div>
          {days.map((day) => (
            <span key={day}>{day}</span>
          ))}
        </div>
      </div>
    </figure>
  );
}

function RecentOrders({
  store,
  filterable,
}: {
  store: Sample;
  filterable: boolean;
}) {
  const [filter, setFilter] = useState('All statuses');
  return (
    <div className={styles.panel}>
      <div className={styles.listHeader}>
        Recent orders
        {filterable && (
          <select
            aria-label="Preview order status"
            value={filter}
            onChange={(e) => setFilter(e.target.value)}
          >
            {['All statuses', ...Object.keys(tones)].map((status) => (
              <option key={status}>{status}</option>
            ))}
          </select>
        )}
      </div>
      <table aria-label="Recent fictional orders">
        <thead>
          <tr>
            <th>Order</th>
            <th>Status</th>
            <th>Total</th>
          </tr>
        </thead>
        <tbody>
          {store.orders
            .filter(
              ([, status]) => filter === 'All statuses' || filter === status,
            )
            .map(([id, status, total]) => (
              <tr key={id}>
                <th scope="row">{id}</th>
                <td>
                  <Badge tone={tones[status]}>{status}</Badge>
                </td>
                <td>{total}</td>
              </tr>
            ))}
        </tbody>
      </table>
    </div>
  );
}

function Inventory({ store }: { store: Sample }) {
  return (
    <div className={styles.panel}>
      <DataTable caption="Fictional inventory">
        <thead>
          <tr>
            {[
              'Product',
              'On hand',
              'Reserved',
              'Available',
              'Reorder at',
              'Status',
            ].map((name) => (
              <th scope="col" key={name}>
                {name}
              </th>
            ))}
          </tr>
        </thead>
        <tbody>
          {store.stock.map((balance, i) => {
            const [onHand, reserved, threshold] = balance;
            const available = onHand - reserved;
            const low = isLowStock(balance);
            return (
              <tr key={products[i]}>
                <th scope="row">{products[i]}</th>
                <td>{onHand}</td>
                <td>{reserved}</td>
                <td>{available}</td>
                <td>{threshold}</td>
                <td>
                  <Badge tone={low ? 'warning' : 'success'}>
                    {low ? 'Low stock' : 'Above threshold'}
                  </Badge>
                </td>
              </tr>
            );
          })}
        </tbody>
      </DataTable>
    </div>
  );
}

export function ProductPreview() {
  const [view, setView] = useState<View>('Dashboard');
  const [store, setStore] = useState<Sample>(stores[0]);
  const totals = [
    [CircleDollarSign, 'Confirmed sales', usd(sum(store.sales))],
    [ShoppingBag, 'Confirmed orders', sum(store.counts)],
    [Clock3, 'Active reservations', store.holds],
    [PackageOpen, 'Low-stock products', store.stock.filter(isLowStock).length],
  ] as const;
  return (
    <section aria-label="Interactive product preview" className={styles.frame}>
      <div className={styles.window}>
        <div className={styles.side}>
          <div className={site.brand}>
            <Wordmark />
          </div>
          <div
            className={styles.menu}
            role="group"
            aria-label="Preview screens"
          >
            {views.map(([Icon, name]) => (
              <button
                key={name}
                type="button"
                aria-pressed={view === name}
                onClick={() => setView(name)}
              >
                <Icon size={18} aria-hidden="true" />
                {name}
              </button>
            ))}
          </div>
        </div>
        <div className={styles.body}>
          <div className={styles.top}>
            <h2>{view}</h2>
            <span>Fictional data</span>
            <label>
              <Store size={16} aria-hidden="true" />
              <select
                aria-label="Preview store"
                value={store.name}
                onChange={(e) => setStore(stores[e.target.selectedIndex]!)}
              >
                {stores.map(({ name }) => (
                  <option key={name}>{name}</option>
                ))}
              </select>
              <ChevronDown size={16} aria-hidden="true" />
            </label>
          </div>
          <p className="sr-only" role="status">
            {store.name}, {view}. Fictional data.
          </p>
          {(view === 'Dashboard' || view === 'Analytics') && (
            <>
              <dl
                className={styles.totals}
                aria-label="Sample week and current balances"
              >
                {totals.map(([Icon, name, value]) => (
                  <div key={name}>
                    <dt>
                      <Icon size={18} aria-hidden="true" />
                      {name}
                    </dt>
                    <dd>{value}</dd>
                  </div>
                ))}
              </dl>
              <div className={styles.split}>
                <Chart values={store.sales} />
                {view === 'Dashboard' ? (
                  <RecentOrders store={store} filterable={false} />
                ) : (
                  <Chart orders values={store.counts} />
                )}
              </div>
            </>
          )}
          {view === 'Inventory' && <Inventory store={store} />}
          {view === 'Orders' && <RecentOrders store={store} filterable />}
        </div>
      </div>
    </section>
  );
}
