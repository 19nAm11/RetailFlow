import { describe, expect, it } from 'vitest';
import { movementDates, movementKind } from './movementHistoryFilters';

describe('movement history filters', () => {
  it('includes the entire final UTC day and supports single-day searches', () => {
    expect(movementDates('2024-02-29', '2024-02-29')).toEqual({
      occurredFrom: '2024-02-29T00:00:00.000Z',
      occurredBefore: '2024-03-01T00:00:00.000Z',
    });
  });

  it('handles open-ended ranges and year boundaries', () => {
    expect(movementDates('', '2026-12-31')).toEqual({
      occurredFrom: undefined,
      occurredBefore: '2027-01-01T00:00:00.000Z',
    });
    expect(movementDates('2026-01-01', '')).toEqual({
      occurredFrom: '2026-01-01T00:00:00.000Z',
      occurredBefore: undefined,
    });
  });

  it('rejects impossible calendar dates and reversed ranges', () => {
    expect(movementDates('2026-02-29', '')).toHaveProperty('errors.from');
    expect(movementDates('2026-01-03', '2026-01-01')).toHaveProperty(
      'errors.through',
    );
    expect(movementDates('', '9999-12-31')).toHaveProperty('errors.through');
  });

  it('accepts only API movement types', () => {
    expect(movementKind('expire')).toBe('expire');
    expect(movementKind('release')).toBeUndefined();
    expect(movementKind('constructor')).toBeUndefined();
  });
});
