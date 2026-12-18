import { describe, expect, it } from 'vitest';
import { ApiError } from '@/shared/api/errors';
import {
  adjustmentIssues,
  projectedQuantities,
  quantityDelta,
  validateAdjustment,
} from './adjustmentValidation';

const target = {
  storeId: 'a8db839d-c124-4ab3-9a0f-9acfd96cd222',
  productId: 'ebb5224c-6cba-4b17-b828-1b049efe8851',
};

describe('inventory adjustment input', () => {
  it('requires all three adjustment fields', () => {
    expect(
      validateAdjustment(target, { kind: '', quantity: '', reason: '' }),
    ).toMatchObject({
      issues: {
        fields: {
          kind: expect.any(String),
          quantity: expect.any(String),
          reason: expect.any(String),
        },
      },
    });
  });

  it.each(['0', '-2', '1.5', '1e2', '2,500', '2147483648'])(
    'rejects invalid receipt quantity %s',
    (value) => {
      expect(quantityDelta('receipt', value)).toBeUndefined();
    },
  );

  it('accepts exact whole-number limits and signed corrections', () => {
    expect(quantityDelta('receipt', ' 2147483647 ')).toBe(2147483647);
    expect(quantityDelta('correction', '-2147483648')).toBe(-2147483648);
    expect(quantityDelta('correction', '-2147483649')).toBeUndefined();
    expect(quantityDelta('correction', '+3')).toBe(3);
  });

  it('sends only the appropriate kind-specific reason and validates its format', () => {
    expect(
      validateAdjustment(target, {
        kind: 'receipt',
        quantity: '2',
        reason: ' Arrival at dock 3 ',
      }),
    ).toEqual({
      request: {
        ...target,
        kind: 'receipt',
        quantityDelta: 2,
        reason: 'Arrival at dock 3',
      },
    });
    expect(
      validateAdjustment(target, {
        kind: 'correction',
        quantity: '-1',
        reason: 'COUNT_LOSS',
      }),
    ).toEqual({
      request: {
        ...target,
        kind: 'correction',
        quantityDelta: -1,
        reasonCode: 'COUNT_LOSS',
      },
    });
    expect(
      validateAdjustment(target, {
        kind: 'correction',
        quantity: '1',
        reason: 'count-loss',
      }),
    ).toHaveProperty('issues.fields.reason');
    expect(
      validateAdjustment(target, {
        kind: 'correction',
        quantity: '1',
        reason: 'COUNT\n',
      }),
    ).toHaveProperty('issues.fields.reason');
    expect(
      validateAdjustment(target, {
        kind: 'receipt',
        quantity: '1',
        reason: 'Dock\nthree',
      }),
    ).toHaveProperty('issues.fields.reason');
  });

  it('projects on-hand and available quantities while keeping reservations fixed', () => {
    const current = { onHand: 6, reserved: 4, available: 2 };
    expect(projectedQuantities(current, 7)).toEqual({
      onHand: 13,
      reserved: 4,
      available: 9,
    });
    expect(projectedQuantities(current, -2)).toEqual({
      onHand: 4,
      reserved: 4,
      available: 0,
    });
    expect(projectedQuantities(current, -3)).toEqual({
      onHand: 3,
      reserved: 4,
      available: -1,
    });
  });

  it('maps server field errors and distinguishes stale writes from an ambiguous outcome', () => {
    expect(
      adjustmentIssues(
        new ApiError('http', 'Invalid input.', {
          status: 400,
          errors: {
            '$.quantityDelta': ['Quantity refused.'],
            reasonCode: ['Code refused.'],
            productId: ['Unknown product.'],
          },
        }),
      ),
    ).toEqual({
      fields: { quantity: 'Quantity refused.', reason: 'Code refused.' },
      summary: 'Unknown product.',
    });
    expect(
      adjustmentIssues(
        new ApiError('http', 'Balance changed.', {
          status: 409,
          code: 'inventory-update-conflict',
        }),
      ),
    ).toMatchObject({ recovery: 'refresh', summary: 'Balance changed.' });
    expect(
      adjustmentIssues(new ApiError('network', 'Interrupted.')),
    ).toMatchObject({ recovery: 'reconcile' });
    expect(
      adjustmentIssues(new ApiError('http', 'Forbidden.', { status: 403 })),
    ).toMatchObject({ recovery: 'close' });
  });
});
