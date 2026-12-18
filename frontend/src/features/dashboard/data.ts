import { stores } from '@/features/stores/storeScope';
import type { StoreScope } from '@/features/stores/storeScope';

export const orderStatuses = [
  'Confirmed',
  'Reserved',
  'Cancelled',
  'Expired',
] as const;
export type OrderStatus = (typeof orderStatuses)[number];
export type Period = 'month' | 'week';

export const orders = [
  {
    id: 'RF-10482',
    storeId: 'brooklyn-central',
    day: 31,
    status: 'Confirmed',
    units: 8,
    cents: 42600,
  },
  {
    id: 'RF-10481',
    storeId: 'manhattan-west',
    day: 31,
    status: 'Reserved',
    units: 3,
    cents: 18450,
  },
  {
    id: 'RF-10480',
    storeId: 'queens-north',
    day: 30,
    status: 'Confirmed',
    units: 12,
    cents: 71200,
  },
  {
    id: 'RF-10479',
    storeId: 'brooklyn-central',
    day: 30,
    status: 'Cancelled',
    units: 2,
    cents: 9600,
  },
  {
    id: 'RF-10478',
    storeId: 'jersey-city',
    day: 29,
    status: 'Expired',
    units: 5,
    cents: 24500,
  },
  {
    id: 'RF-10477',
    storeId: 'manhattan-west',
    day: 21,
    status: 'Confirmed',
    units: 6,
    cents: 35750,
  },
] as const satisfies readonly {
  id: string;
  storeId: Exclude<StoreScope, 'all'>;
  day: number;
  status: OrderStatus;
  units: number;
  cents: number;
}[];

export type PeriodData = {
  label: string;
  start: number;
  current: number[];
  previous: number[];
  status: Record<OrderStatus, number>;
  units: number;
  previousUnits: number;
  previousConfirmed: number;
};

export const periods: Record<Period, PeriodData> = {
  month: {
    label: 'May 1 – May 31, 2026',
    start: 1,
    current: [
      4400, 5800, 5100, 7300, 6900, 8600, 7100, 9400, 8600, 11000, 9700, 12500,
      11300, 15100,
    ],
    previous: [
      3700, 5200, 4800, 6000, 6200, 7400, 7600, 8200, 7800, 9400, 8800, 11200,
      10400, 13000,
    ],
    status: { Confirmed: 1518, Reserved: 206, Cancelled: 82, Expired: 36 },
    units: 4286,
    previousUnits: 4011,
    previousConfirmed: 1384,
  },
  week: {
    label: 'May 25 – May 31, 2026',
    start: 25,
    current: [3900, 6500, 5700, 5300, 6400, 6800, 8300],
    previous: [3200, 5500, 4900, 5100, 5200, 6300, 7200],
    status: { Confirmed: 396, Reserved: 54, Cancelled: 22, Expired: 8 },
    units: 1142,
    previousUnits: 970,
    previousConfirmed: 348,
  },
};

const cumulativeShares = [0, 40, 70, 90, 100];

export function periodData(period: Period, scope: StoreScope): PeriodData {
  const data = periods[period];
  if (scope === 'all') return data;

  const storeIndex = stores.findIndex((store) => store.id === scope);
  const lower = cumulativeShares[storeIndex] ?? 0;
  const upper = cumulativeShares[storeIndex + 1] ?? 100;
  const share = (total: number) =>
    Math.floor((total * upper) / 100) - Math.floor((total * lower) / 100);
  return {
    ...data,
    current: data.current.map(share),
    previous: data.previous.map(share),
    status: {
      Confirmed: share(data.status.Confirmed),
      Reserved: share(data.status.Reserved),
      Cancelled: share(data.status.Cancelled),
      Expired: share(data.status.Expired),
    },
    units: share(data.units),
    previousUnits: share(data.previousUnits),
    previousConfirmed: share(data.previousConfirmed),
  };
}

export const integer = new Intl.NumberFormat('en-US');
const usd = new Intl.NumberFormat('en-US', {
  style: 'currency',
  currency: 'USD',
});
const wholeUsd = new Intl.NumberFormat('en-US', {
  style: 'currency',
  currency: 'USD',
  maximumFractionDigits: 0,
});
export const money = (dollars: number, whole = false) =>
  (whole ? wholeUsd : usd).format(dollars);
export const sum = (values: number[]) =>
  values.reduce((total, value) => total + value, 0);
