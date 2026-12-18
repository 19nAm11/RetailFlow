import type { DailyOrder, DailySales } from '@/shared/api/contracts';
import { usdAmount } from '@/shared/format/usd';
import { DataTable } from '@/shared/ui/DataTable';
import { Notice } from '@/shared/ui/feedback';
import { barHeight, cents } from './reportWindow';
import styles from './AnalyticsPage.module.css';

const dayLabel = new Intl.DateTimeFormat('en-US', {
  month: 'short',
  day: 'numeric',
  year: 'numeric',
  timeZone: 'UTC',
});
const statuses = [
  ['reserved', 'Reserved'],
  ['confirmed', 'Confirmed'],
  ['cancelled', 'Cancelled'],
  ['expired', 'Expired'],
] as const;
const integer = new Intl.NumberFormat('en-US');

function label(date: string) {
  return dayLabel.format(new Date(`${date}T00:00:00Z`));
}

type Bucket = {
  date: string;
  parts: { value: bigint; style: string | undefined }[];
};
function BarPlot({
  buckets,
  format,
  description,
}: {
  buckets: Bucket[];
  format: (value: bigint) => string;
  description: string;
}) {
  const amounts = buckets.map((bucket) =>
    bucket.parts.reduce((sum, part) => sum + part.value, 0n),
  );
  const ceiling = amounts.reduce(
    (max, value) => (value > max ? value : max),
    0n,
  );
  const start = buckets[0]?.date;
  const end = buckets.at(-1)?.date;
  return (
    <figure className={styles.chart}>
      <div role="img" aria-label={description} className={styles.plot}>
        <div className={styles.axis} aria-hidden="true">
          <span>{format(ceiling)}</span>
          <span>{format(0n)}</span>
        </div>
        <div className={styles.chartPlot} aria-hidden="true">
          <div
            className={styles.bars}
            style={{
              gridTemplateColumns: `repeat(${buckets.length}, minmax(0, 1fr))`,
              columnGap: buckets.length > 60 ? 0 : 2,
            }}
          >
            {buckets.map((bucket, index) => (
              <div
                key={bucket.date}
                className={styles.bar}
                title={`${label(bucket.date)} · ${format(amounts[index] ?? 0n)}`}
              >
                {bucket.parts.map((part) => (
                  <span
                    key={part.style}
                    className={part.style}
                    style={{ height: barHeight(part.value, ceiling) }}
                  />
                ))}
              </div>
            ))}
          </div>
        </div>
      </div>
      <figcaption className={styles.dates}>
        <span>{start && label(start)}</span>
        {end !== start && end && <span>{label(end)}</span>}
      </figcaption>
    </figure>
  );
}

export function ConfirmedSalesChart({ days }: { days: DailySales[] }) {
  const orders = days.reduce(
    (sum, row) => sum + BigInt(row.completedOrders),
    0n,
  );
  const amount = days.reduce(
    (sum, row) => sum + cents(row.completedSalesUsd),
    0n,
  );
  return (
    <>
      <dl className={styles.metrics}>
        <div>
          <dt>Total confirmed sales</dt>
          <dd>{usdAmount(amount)}</dd>
        </div>
        <div>
          <dt>Confirmed orders</dt>
          <dd>{integer.format(orders)}</dd>
        </div>
      </dl>
      {orders === 0n ? (
        <Notice tone="neutral">No sales were confirmed in this period.</Notice>
      ) : (
        <>
          <BarPlot
            description="Confirmed sales in USD by UTC confirmation date. Exact values are available in the sales data table."
            buckets={days.map((row) => ({
              date: row.date,
              parts: [
                { value: cents(row.completedSalesUsd), style: styles.sales },
              ],
            }))}
            format={usdAmount}
          />
          <details className={styles.chartData}>
            <summary>View confirmed sales data</summary>
            <DataTable caption="Daily confirmed sales">
              <thead>
                <tr>
                  <th scope="col">Date (UTC)</th>
                  <th scope="col" data-align="end">
                    Confirmed orders
                  </th>
                  <th scope="col" data-align="end">
                    Sales (USD)
                  </th>
                </tr>
              </thead>
              <tbody>
                {days.map((row) => (
                  <tr key={row.date}>
                    <th scope="row">{label(row.date)}</th>
                    <td data-align="end">
                      {integer.format(row.completedOrders)}
                    </td>
                    <td data-align="end">
                      {usdAmount(cents(row.completedSalesUsd))}
                    </td>
                  </tr>
                ))}
              </tbody>
            </DataTable>
          </details>
        </>
      )}
    </>
  );
}

export function DailyOrdersChart({ days }: { days: DailyOrder[] }) {
  const buckets = days.map((row) => ({
    date: row.date,
    parts: statuses.map(([status]) => ({
      value: BigInt(row[status]),
      style: styles[status],
    })),
  }));
  if (!buckets.some((row) => row.parts.some((part) => part.value > 0n)))
    return (
      <Notice tone="neutral">No orders were created in this period.</Notice>
    );
  return (
    <>
      <BarPlot
        description="Daily orders by UTC creation date, stacked by current order status. Exact counts are available in the daily order data table."
        buckets={buckets}
        format={(value) => integer.format(value)}
      />
      <div
        className={styles.legend}
        role="group"
        aria-label="Order status legend"
      >
        {statuses.map(([status, title]) => (
          <span key={status}>
            <i aria-hidden="true" className={styles[status]} />
            {title}
          </span>
        ))}
      </div>
      <details className={styles.chartData}>
        <summary>View daily order data</summary>
        <DataTable caption="Daily orders by status">
          <thead>
            <tr>
              <th scope="col">Date (UTC)</th>
              {statuses.map(([key, title]) => (
                <th scope="col" data-align="end" key={key}>
                  {title}
                </th>
              ))}
            </tr>
          </thead>
          <tbody>
            {days.map((row) => (
              <tr key={row.date}>
                <th scope="row">{label(row.date)}</th>
                {statuses.map(([key]) => (
                  <td key={key} data-align="end">
                    {integer.format(row[key])}
                  </td>
                ))}
              </tr>
            ))}
          </tbody>
        </DataTable>
      </details>
    </>
  );
}
