import type { MovementQuery } from '@/shared/api/contracts';
import { utcDateRange } from '@/shared/format/utcDateRange';

export const movementLabels = {
  receipt: 'Stock receipt',
  correction: 'Manual correction',
  reserve: 'Reservation',
  confirm: 'Order confirmation',
  cancel: 'Cancellation release',
  expire: 'Expiry release',
} satisfies Record<NonNullable<MovementQuery['kind']>, string>;

export function movementDates(from: string, through: string) {
  const range = utcDateRange(from, through);
  if ('errors' in range) return range;
  return {
    occurredFrom: range.fromInclusive,
    occurredBefore: range.beforeExclusive,
  };
}

export function movementKind(value: string) {
  return Object.hasOwn(movementLabels, value)
    ? (value as keyof typeof movementLabels)
    : undefined;
}
