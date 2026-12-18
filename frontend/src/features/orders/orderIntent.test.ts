import { describe, expect, it } from 'vitest';
import { ApiError } from '@/shared/api/errors';
import {
  orderEstimate,
  orderFailureState,
  orderRequest,
  prepareOrder,
  readQuantity,
} from './orderIntent';
import type { OrderLine } from './orderIntent';

const store = 'a8db839d-c124-4ab3-9a0f-9acfd96cd222';
const mug: OrderLine = {
  id: 'ebb5224c-6cba-4b17-b828-1b049efe8851',
  name: 'Mug',
  sku: 'MUG',
  quantity: '2',
  unitPrice: '9999999999.99',
};
const bowl: OrderLine = {
  id: '38b5224c-6cba-4b17-b828-1b049efe8852',
  name: 'Bowl',
  sku: 'BOWL',
  quantity: '01',
  unitPrice: '0.10',
};

describe('order submission intent', () => {
  it('normalizes line order and quantities, while omitting prices and display data', () => {
    expect(orderRequest(store, [mug, bowl])).toEqual({
      storeId: store,
      items: [
        { productId: bowl.id, quantity: 1 },
        { productId: mug.id, quantity: 2 },
      ],
    });
    expect(orderRequest(store, [mug, bowl])).toEqual(
      orderRequest(store, [bowl, mug]),
    );
  });

  it.each(['0', '-1', '1.5', '1e3', '2147483648'])(
    'rejects unsupported quantity %s',
    (quantity) => {
      expect(readQuantity(quantity)).toBeUndefined();
      expect(orderRequest(store, [{ ...mug, quantity }])).toBeUndefined();
    },
  );

  it('rejects duplicate products and calculates estimates in exact cents', () => {
    expect(
      orderRequest(store, [mug, { ...mug, quantity: '1' }]),
    ).toBeUndefined();
    expect(orderEstimate([mug, bowl])).toBe(2_000_000_000_008n);
  });

  it('reuses the key for retries and creates a fresh key when the request changes', () => {
    const draft = orderRequest(store, [mug, bowl])!;
    const original = prepareOrder(draft, [mug, bowl]);
    expect(
      prepareOrder(orderRequest(store, [bowl, mug])!, [bowl, mug], original)
        .key,
    ).toBe(original.key);
    const changed = { ...mug, quantity: '3' };
    expect(
      prepareOrder(
        orderRequest(store, [changed, bowl])!,
        [changed, bowl],
        original,
      ).key,
    ).not.toBe(original.key);
    expect(prepareOrder(draft, [mug, bowl]).key).not.toBe(original.key);
    const anotherStore = '831daa2d-b2db-420f-96a7-ad2208ff382c';
    expect(
      prepareOrder(
        orderRequest(anotherStore, [mug, bowl])!,
        [mug, bowl],
        original,
      ).key,
    ).not.toBe(original.key);
  });

  it('keeps ambiguous attempts locked and unlocks confirmed stock rejections', () => {
    expect(
      orderFailureState(new ApiError('network', 'Interrupted'), false),
    ).toBe('pending');
    expect(
      orderFailureState(
        new ApiError('http', 'Forbidden', { status: 403, code: 'forbidden' }),
        true,
      ),
    ).toBe('pending');
    expect(
      orderFailureState(
        new ApiError('http', 'Insufficient stock', {
          status: 409,
          code: 'insufficient-stock',
        }),
        true,
      ),
    ).toBe('rejected');
    expect(
      orderFailureState(
        new ApiError('http', 'Already bound', {
          status: 409,
          code: 'idempotency-conflict',
        }),
        false,
      ),
    ).toBe('conflict');
  });
});
