import {
  ArrowDownRight,
  ArrowUpRight,
  CalendarDays,
  Package,
  ReceiptText,
  ShoppingBag,
  Wallet,
} from 'lucide-react';
import { useState } from 'react';
import { storeName, useStoreScope } from '@/features/stores/storeScope';
import { SelectField } from '@/shared/ui/controls';
import { PageHeading } from '@/shared/ui/PageHeading';
import { SalesChart, StatusChart } from './Charts';
import { integer, money, periodData, sum } from './data';
import type { Period, PeriodData } from './data';
import { OrdersPanel } from './OrdersPanel';
import styles from './dashboard.module.css';

const metricIcons = [Wallet, ShoppingBag, Package, ReceiptText];

function Metrics({ data }: { data: PeriodData }) {
  const sales = sum(data.current);
  const previous = sum(data.previous);
  const metrics = [
    { label: 'Confirmed sales', value: money(sales), change: sales / previous },
    {
      label: 'Confirmed orders',
      value: integer.format(data.status.Confirmed),
      change: data.status.Confirmed / data.previousConfirmed,
    },
    {
      label: 'Units sold',
      value: integer.format(data.units),
      change: data.units / data.previousUnits,
    },
    {
      label: 'Average order value',
      value: money(sales / data.status.Confirmed),
      change:
        sales / data.status.Confirmed / (previous / data.previousConfirmed),
    },
  ];
  return (
    <section className={styles.metrics} aria-label="Key metrics">
      {metrics.map((metric, index) => {
        const Icon = metricIcons[index] ?? Wallet;
        const percent = (metric.change - 1) * 100;
        const Arrow = percent < 0 ? ArrowDownRight : ArrowUpRight;
        return (
          <article key={metric.label} className={styles.metric}>
            <div className={styles.metricHead}>
              <span className={styles.metricIcon} data-color={index}>
                <Icon size={18} aria-hidden="true" />
              </span>
              <h2>{metric.label}</h2>
            </div>
            <strong>{metric.value}</strong>
            <p>
              <span
                className={styles.trend}
                data-down={percent < 0 || undefined}
              >
                <Arrow size={14} aria-hidden="true" />
                {percent >= 0 ? '+' : '−'}
                {Math.abs(percent).toFixed(1)}%
              </span>{' '}
              vs. previous period
            </p>
          </article>
        );
      })}
    </section>
  );
}

export function Dashboard({ analytics = false }: { analytics?: boolean }) {
  const [period, setPeriod] = useState<Period>('month');
  const { scope } = useStoreScope();
  const data = periodData(period, scope);

  return (
    <>
      <PageHeading
        title={analytics ? 'Analytics' : 'Dashboard overview'}
        description={
          analytics
            ? `Review confirmed sales and order status for ${storeName(scope)}.`
            : 'Track sales and order activity across your stores.'
        }
      >
        <div className={styles.pageActions}>
          <SelectField
            label="Reporting period"
            hideLabel
            icon={<CalendarDays size={16} />}
            value={period}
            onChange={(event) =>
              setPeriod(event.target.value === 'week' ? 'week' : 'month')
            }
          >
            <option value="month">May 2026</option>
            <option value="week">May 25–31, 2026</option>
          </SelectField>
        </div>
      </PageHeading>
      <p className={styles.dateRange}>
        {data.label} <span>UTC</span>
      </p>
      <Metrics data={data} />
      <div className={styles.charts}>
        <SalesChart data={data} />
        <StatusChart data={data} />
      </div>
      {!analytics && <OrdersPanel period={period} overview />}
    </>
  );
}
