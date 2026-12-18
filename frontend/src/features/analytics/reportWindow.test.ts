import { describe, expect, it } from 'vitest';
import {
  barHeight,
  cents,
  defaultReportDates,
  readReportWindow,
} from './reportWindow';
import { usdAmount } from '@/shared/format/usd';

describe('analytics reporting windows', () => {
  it('uses the latest 30 UTC dates by default', () => {
    expect(defaultReportDates(new Date('2026-01-01T23:00:00-05:00'))).toEqual({
      from: '2025-12-04',
      through: '2026-01-02',
    });
  });

  it('converts an inclusive UTC date to half-open API windows', () => {
    expect(readReportWindow('2024-02-29', '2024-02-29')).toEqual({
      dates: { from: '2024-02-29', to: '2024-03-01' },
      timestamps: {
        from: '2024-02-29T00:00:00.000Z',
        to: '2024-03-01T00:00:00.000Z',
      },
    });
    expect(readReportWindow('2024-01-01', '2024-12-31')).toHaveProperty(
      'dates',
    );
    expect(readReportWindow('2024-01-01', '2025-01-01')).toHaveProperty(
      'error',
    );
  });

  it('keeps exact cents and scales large values only for bar geometry', () => {
    const exact = cents('9999999999990000.01') + cents('0.04');
    expect(usdAmount(exact)).toBe('$9,999,999,999,990,000.05');
    expect(barHeight(exact, exact * 2n)).toBe('50%');
    expect(barHeight(0n, 0n)).toBe('0%');
  });
});
