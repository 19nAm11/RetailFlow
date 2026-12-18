import type { CSSProperties } from 'react';
import { DataTable } from '@/shared/ui/DataTable';
import { integer, money, orderStatuses, sum } from './data';
import type { PeriodData } from './data';
import styles from './dashboard.module.css';

const statusColors = ['#6546e6', '#8165c6', '#a96314', '#667089'];
const scale = 16000;

export function SalesChart({ data }: { data: PeriodData }) {
  const labelAt = (index: number) =>
    `May ${Math.round(data.start + (index / (data.current.length - 1)) * (31 - data.start))}`;

  return (
    <section className={styles.panel} id="sales" aria-labelledby="sales-title">
      <div className={styles.panelHeader}>
        <div>
          <h2 id="sales-title">Sales performance</h2>
          <p>Confirmed sales compared with the previous period</p>
        </div>
      </div>
      <figure className={styles.salesFigure}>
        <figcaption className={styles.chartLegend}>
          <span>
            <i className={styles.currentDot} /> Current period
          </span>
          <span>
            <i className={styles.previousDot} /> Previous period
          </span>
        </figcaption>
        <div className={styles.chart} aria-hidden="true">
          <div className={styles.yAxis}>
            {['$16k', '$12k', '$8k', '$4k', '$0'].map((label) => (
              <span key={label}>{label}</span>
            ))}
          </div>
          <div className={styles.plot}>
            <div className={styles.guides}>
              <i />
              <i />
              <i />
              <i />
              <i />
            </div>
            {data.current.map((value, index) => (
              <div
                className={styles.barGroup}
                key={index}
                title={`${labelAt(index)} · ${money(value, true)}`}
              >
                <span
                  className={styles.previousBar}
                  style={{
                    height: `${((data.previous[index] ?? 0) / scale) * 100}%`,
                  }}
                />
                <span
                  className={styles.currentBar}
                  style={{ height: `${(value / scale) * 100}%` }}
                />
              </div>
            ))}
          </div>
          <div className={styles.xAxis}>
            {[0, 0.24, 0.5, 0.76, 1].map((fraction) => (
              <span key={fraction}>
                {labelAt(Math.round(fraction * (data.current.length - 1)))}
              </span>
            ))}
          </div>
        </div>
        <details className={styles.chartData}>
          <summary>View sales comparison data</summary>
          <DataTable caption="Sales comparison">
            <thead>
              <tr>
                <th scope="col">Date</th>
                <th scope="col" data-align="end">
                  Current period
                </th>
                <th scope="col" data-align="end">
                  Previous period
                </th>
              </tr>
            </thead>
            <tbody>
              {data.current.map((value, index) => (
                <tr key={index}>
                  <th scope="row">{labelAt(index)}</th>
                  <td data-align="end">{money(value, true)}</td>
                  <td data-align="end">
                    {money(data.previous[index] ?? 0, true)}
                  </td>
                </tr>
              ))}
            </tbody>
          </DataTable>
        </details>
      </figure>
    </section>
  );
}

export function StatusChart({ data }: { data: PeriodData }) {
  const counts = data.status;
  const total = sum(Object.values(counts));
  const segments = orderStatuses.map((status, index) => {
    const start =
      (sum(orderStatuses.slice(0, index).map((key) => counts[key])) / total) *
      100;
    const end = start + (counts[status] / total) * 100;
    return `${statusColors[index]} ${start}% ${end}%`;
  });

  return (
    <section className={styles.panel} aria-labelledby="status-title">
      <div className={styles.panelHeader}>
        <div>
          <h2 id="status-title">Order status</h2>
          <p>Current status of orders in this period</p>
        </div>
      </div>
      <div
        className={styles.donut}
        style={{ background: `conic-gradient(${segments.join(', ')})` }}
      >
        <div>
          <strong>{integer.format(total)}</strong>
          <span>Total orders</span>
        </div>
      </div>
      <ul className={styles.statusLegend}>
        {orderStatuses.map((status, index) => (
          <li key={status}>
            <i
              style={{ '--status-color': statusColors[index] } as CSSProperties}
              aria-hidden="true"
            />
            <span>{status}</span>
            <strong>{integer.format(counts[status])}</strong>
          </li>
        ))}
      </ul>
    </section>
  );
}
