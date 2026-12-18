import { utcDateRange } from '@/shared/format/utcDateRange';

const dayLength = 86_400_000;
export const maxReportDays = 366;

export function defaultReportDates(now: Date) {
  const through = now.toISOString().slice(0, 10);
  const start = new Date(`${through}T00:00:00Z`);
  start.setUTCDate(start.getUTCDate() - 29);
  return { from: start.toISOString().slice(0, 10), through };
}

export function readReportWindow(from: string, through: string) {
  if (!from || !through)
    return { error: 'Choose a start and end date.' } as const;
  const range = utcDateRange(from, through);
  if ('errors' in range)
    return { error: range.errors.from ?? range.errors.through } as const;
  const start = range.fromInclusive!;
  const end = range.beforeExclusive!;
  if ((Date.parse(end) - Date.parse(start)) / dayLength > maxReportDays)
    return { error: 'Choose a date range of up to 366 days.' } as const;
  return {
    dates: { from, to: end.slice(0, 10) },
    timestamps: { from: start, to: end },
  } as const;
}

export function cents(usd: string) {
  return BigInt(usd.replace('.', ''));
}

export function barHeight(value: bigint, ceiling: bigint) {
  return ceiling > 0n ? `${Number((value * 10_000n) / ceiling) / 100}%` : '0%';
}
