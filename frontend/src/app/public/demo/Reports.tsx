import {
  ArrowUpRight,
  Boxes,
  CircleDollarSign,
  Clock3,
  Package,
  ShoppingBag,
  Store,
  TriangleAlert,
} from 'lucide-react';
import type { LucideIcon } from 'lucide-react';
import { Link } from 'react-router';
import { DataTable } from '@/shared/ui/DataTable';
import { demo } from './queries';
import type { Scope } from './queries';
import { money, scopedPath, count } from './display';
import { OrderRow } from './Lists';
import styles from './demo.module.css';

type ReportProps = { scope: Scope };

function Metrics({
  scope,
  analytics = false,
}: ReportProps & { analytics?: boolean }) {
  const tiles: [LucideIcon, string, string, string][] = [
    [CircleDollarSign, 'Confirmed sales', money(scope.sales), 'violet'],
    ...(analytics
      ? []
      : ([
          [Store, 'Total stores', count(scope.stores.length), 'blue'],
          [Package, 'Total products', count(demo.products.length), 'teal'],
        ] as [LucideIcon, string, string, string][])),
    analytics
      ? [ShoppingBag, 'Confirmed orders', count(scope.confirmed), 'blue']
      : [Boxes, 'Available inventory', count(scope.available), 'green'],
    analytics
      ? [Boxes, 'Units sold', count(scope.units), 'green']
      : [Clock3, 'Active reservations', count(scope.reservations), 'orange'],
    [TriangleAlert, 'Low-stock alerts', count(scope.alerts.length), 'red'],
  ];
  return (
    <dl className={styles.metrics}>
      {tiles.map(([Icon, label, value, color]) => (
        <div key={label} data-color={color}>
          <dt>
            <Icon size={18} aria-hidden="true" />
            {label}
          </dt>
          <dd>{value}</dd>
        </div>
      ))}
    </dl>
  );
}

function Trend({ scope }: { scope: Scope }) {
  const { trend } = scope;
  const highest = Math.max(...trend.map((day) => day.value));
  const ceiling = Math.max(100000, Math.ceil(highest / 100000) * 100000);
  const points = trend.map(({ value }, i) => ({
    x: 6 + i * 48,
    y: 174 - (value / ceiling) * 168,
  }));
  const curve = points
    .map(({ x, y }, i) =>
      i === 0
        ? 'M' + x + ' ' + y
        : `C${x - 25} ${points[i - 1]!.y} ${x - 23} ${y} ${x} ${y}`,
    )
    .join(' ');
  return (
    <section className={styles.card}>
      <div className={styles.cardTitle}>
        <h2>Sales trend</h2>
        <span className={styles.legend}>Confirmed sales</span>
      </div>
      <figure className={styles.figure}>
        <div className={styles.plot} aria-hidden="true">
          <div className={styles.axis}>
            {[4, 3, 2, 1, 0].map((n) => (
              <span key={n}>${count((n * ceiling) / 400)}</span>
            ))}
          </div>
          <svg viewBox="0 0 636 180" preserveAspectRatio="none">
            <defs>
              <linearGradient id="demo-sales" x1="0" x2="0" y1="0" y2="1">
                <stop stopColor="#7554fc" stopOpacity=".3" />
                <stop offset="1" stopColor="#7554fc" stopOpacity=".015" />
              </linearGradient>
            </defs>
            {[6, 48, 90, 132, 174].map((y) => (
              <path
                key={y}
                d={'M0 ' + y + ' H636'}
                stroke="#dedfeb"
                strokeDasharray="4 4"
              />
            ))}
            <path d={curve + ' V174 H6 Z'} fill="url(#demo-sales)" />
            <path
              d={curve}
              stroke="var(--accent)"
              strokeWidth="3"
              vectorEffect="non-scaling-stroke"
              fill="none"
            />
            {points.map(({ x, y }, i) => (
              <circle
                key={x}
                cx={x}
                cy={y}
                r={i === points.length - 1 ? 5 : 3.5}
                fill={i === points.length - 1 ? 'var(--accent)' : 'white'}
                stroke="var(--accent)"
                strokeWidth="2"
              />
            ))}
          </svg>
          <div className={styles.days}>
            {trend.map(({ date }, i) => (
              <span key={date}>
                {i === 0 ? 'Jun ' : ''}
                {Number(date.slice(8))}
              </span>
            ))}
          </div>
        </div>
        <figcaption className="sr-only">
          Daily confirmed sales in USD by UTC date.{' '}
          {trend.map(({ date, value }) => date + ' ' + money(value)).join(', ')}
        </figcaption>
      </figure>
      <details className={styles.daily}>
        <summary>Daily sales figures</summary>
        <DataTable caption="Daily confirmed sales">
          <thead>
            <tr>
              <th scope="col">Date (UTC)</th>
              <th scope="col">Confirmed sales</th>
            </tr>
          </thead>
          <tbody>
            {trend.map((day) => (
              <tr key={day.date}>
                <th scope="row">{day.date}</th>
                <td>{money(day.value)}</td>
              </tr>
            ))}
          </tbody>
        </DataTable>
      </details>
    </section>
  );
}

function InventorySummary({ scope }: ReportProps) {
  const total = scope.inventory.length;
  const empty = scope.inventory.filter((b) => b.available === 0).length;
  const healthy = total - scope.alerts.length;
  const segments = [
    ['Above threshold', healthy, '#6040e5'],
    ['Low, still available', scope.alerts.length - empty, '#f2a12c'],
    ['None available', empty, '#dd4b68'],
  ] as const;
  return (
    <section className={styles.card}>
      <div className={styles.cardTitle}>
        <h2>Inventory summary</h2>
      </div>
      <div className={styles.summary}>
        <div
          className={styles.ring}
          aria-hidden="true"
          style={{
            background: `conic-gradient(#6040e5 0 ${(healthy / total) * 100}%,#f2a12c 0 ${((total - empty) / total) * 100}%,#dd4b68 0)`,
          }}
        >
          <div>
            <strong>{count(total)}</strong>Balances
          </div>
        </div>
        <dl aria-label="Store and product balances by stock level">
          {segments.map(([name, value, color]) => (
            <div key={name}>
              <dt>
                <span style={{ background: color }} />
                {name}
              </dt>
              <dd>{value}</dd>
            </div>
          ))}
        </dl>
      </div>
      <dl className={styles.units}>
        {(
          [
            ['On hand', scope.onHand],
            ['Reserved', scope.reserved],
            ['Available', scope.available],
          ] as const
        ).map(([name, value]) => (
          <div key={name}>
            <dt>{name}</dt>
            <dd>{count(value)}</dd>
          </div>
        ))}
      </dl>
    </section>
  );
}

function Alerts({ scope }: ReportProps) {
  return (
    <section className={styles.card}>
      <div className={styles.cardTitle}>
        <h2>Low-stock alerts</h2>
        <Link to={scopedPath('inventory', scope.store?.id)}>
          Inventory <ArrowUpRight size={15} aria-hidden="true" />
        </Link>
      </div>
      <ul className={styles.alerts}>
        {scope.alerts.slice(0, 5).map((b) => (
          <li key={b.store.id + b.product.id}>
            <div>
              {b.product.name}
              <small className={styles.sub}>
                {b.store.name} · Threshold {b.threshold}
              </small>
            </div>
            <strong>{b.available} available</strong>
          </li>
        ))}
      </ul>
    </section>
  );
}

export function Dashboard({ scope }: ReportProps) {
  return (
    <>
      <Metrics scope={scope} />
      <div className={styles.panels}>
        <Trend scope={scope} />
        <InventorySummary scope={scope} />
        <section className={styles.card}>
          <div className={styles.cardTitle}>
            <h2>Recent orders</h2>
            <Link to={scopedPath('orders', scope.store?.id)}>
              All orders <ArrowUpRight size={15} aria-hidden="true" />
            </Link>
          </div>
          <DataTable caption="Recent orders">
            <thead>
              <tr>
                {['Order', 'Store', 'Status', 'Total'].map((name) => (
                  <th key={name} scope="col">
                    {name}
                  </th>
                ))}
              </tr>
            </thead>
            <tbody>
              {scope.orders.slice(0, 5).map((order) => (
                <OrderRow key={order.id} order={order} recent />
              ))}
            </tbody>
          </DataTable>
        </section>
        <Alerts scope={scope} />
      </div>
    </>
  );
}

export function Analytics({ scope }: ReportProps) {
  return (
    <>
      <Metrics scope={scope} analytics />
      <div className={styles.panels}>
        <Trend scope={scope} />
        <InventorySummary scope={scope} />
        <section className={styles.card}>
          <div className={styles.cardTitle}>
            <h2>Top products</h2>
            <span>By units sold</span>
          </div>
          <DataTable caption="Top products by confirmed units">
            <thead>
              <tr>
                <th scope="col">Product</th>
                <th scope="col">Units sold</th>
                <th scope="col">Sales</th>
              </tr>
            </thead>
            <tbody>
              {scope.top.map(({ product, units, sales }) => (
                <tr key={product.id}>
                  <th scope="row">
                    {product.name}
                    <small className={styles.sub}>{product.sku}</small>
                  </th>
                  <td>{units}</td>
                  <td>{money(sales)}</td>
                </tr>
              ))}
            </tbody>
          </DataTable>
        </section>
        <Alerts scope={scope} />
      </div>
    </>
  );
}
