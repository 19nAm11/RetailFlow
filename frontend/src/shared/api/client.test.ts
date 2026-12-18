import { afterEach, describe, expect, it, vi } from 'vitest';
import { ApiError, createApiClient } from './client';

const storeId = 'f7d83b4d-c7f9-4b29-846a-1e0a0d0316c3';
const productId = 'e04dcdf4-574a-4ccc-9a57-93da3dbcbed5';
const orderId = '821e31b3-d5ff-47d3-b5ac-ffada59ad15a';
const correlationId = '7e412415-fa7c-485f-afcd-206a0883b655';
const cart = { storeId, items: [{ productId, quantity: 2 }] };
const window = {
  storeIds: [storeId],
  from: '2026-05-01T00:00:00+00:00',
  to: '2026-06-01T00:00:00Z',
};
const orderJson = JSON.stringify({
  id: orderId,
  storeId,
  status: 'confirmed',
  totalAmount: 24.9,
  currency: 'USD',
  createdAt: '2026-05-01T00:00:00Z',
  expiresAt: '2026-05-01T00:10:00Z',
  closedAt: '2026-05-01T00:01:00Z',
  items: [
    { productId, sku: 'ABC', quantity: 2, unitPrice: 12.45, lineTotal: 24.9 },
  ],
});
const storesJson = JSON.stringify({
  items: [
    {
      id: storeId,
      code: 'RF01',
      name: 'North',
      city: 'Tampa',
      region: 'FL',
      countryCode: 'US',
      isActive: true,
      createdAt: '2026-05-01T00:00:00Z',
      updatedAt: '2026-05-01T00:00:00Z',
    },
  ],
  nextCursor: null,
});

function json(
  body: string,
  status = 200,
  headers: Record<string, string> = {},
) {
  return new Response(body, {
    status,
    headers: { 'Content-Type': 'application/json; charset=utf-8', ...headers },
  });
}

function problem(
  status: number,
  code: string,
  headers?: Record<string, string>,
) {
  return json(
    JSON.stringify({
      status,
      code,
      type: `/api/v1/problems/${code}`,
      detail: 'The operation could not be completed.',
      correlationId: 'body-correlation',
      errors: { 'items[0].quantity': ['Invalid quantity.'] },
    }),
    status,
    { 'Content-Type': 'application/problem+json', ...headers },
  );
}

function setup(baseUrl = '/api/v1') {
  const fetch = vi.fn<typeof globalThis.fetch>();
  const getAccessToken = vi.fn(() => 'session-token');
  const onUnauthorized = vi.fn();
  return {
    fetch,
    getAccessToken,
    onUnauthorized,
    api: createApiClient({ baseUrl, fetch, getAccessToken, onUnauthorized }),
  };
}

afterEach(() => vi.useRealTimers());

describe('RetailFlow API client', () => {
  it('uses the configured prefix, escaped filters, current token and caller signal', async () => {
    const { fetch, api, getAccessToken } = setup('/gateway/retail/');
    const signal = new AbortController().signal;
    getAccessToken.mockReturnValue('current-token');
    fetch.mockResolvedValueOnce(
      json(storesJson, 200, { 'X-Correlation-ID': correlationId }),
    );

    const response = await api.listStores(
      { code: 'A+B', cursor: 'opaque &=/+' },
      { signal },
    );
    expect(response).toMatchObject({
      data: { items: [{ id: storeId }], nextCursor: null },
      correlationId,
      status: 200,
    });
    expect(fetch).toHaveBeenCalledWith(
      '/gateway/retail/stores?code=A%2BB&cursor=opaque+%26%3D%2F%2B',
      expect.objectContaining({
        method: 'GET',
        signal,
        mode: 'same-origin',
        credentials: 'omit',
        redirect: 'error',
      }),
    );
    const headers = new Headers(fetch.mock.calls[0]?.[1]?.headers);
    expect(headers.get('Authorization')).toBe('Bearer current-token');
    expect(headers.has('Content-Type')).toBe(false);
    expect(getAccessToken).toHaveBeenCalledWith(signal);
  });

  it('decodes analytics amounts exactly and keeps UTC offsets and store lists in one query value', async () => {
    const { fetch, api } = setup();
    fetch.mockResolvedValueOnce(
      json('{"completedOrders":2,"completedSalesUsd":9999999999990000.01}'),
    );
    const response = await api.getSales({
      ...window,
      storeIds: [storeId, productId],
    });
    expect(response.data).toEqual({
      completedOrders: 2,
      completedSalesUsd: '9999999999990000.01',
    });
    const query = fetch.mock.calls[0]?.[0];
    expect(query).toBe(
      `/api/v1/analytics/sales?storeIds=${storeId}%2C${productId}&from=2026-05-01T00%3A00%3A00%2B00%3A00&to=2026-06-01T00%3A00%3A00Z`,
    );
  });

  it('handles 204 without parsing and serializes a typed request body', async () => {
    const { fetch, api } = setup();
    fetch.mockResolvedValueOnce(
      new Response(null, {
        status: 204,
        headers: { 'X-Correlation-ID': correlationId },
      }),
    );
    await expect(
      api.updateReorderThreshold(storeId, productId, 8),
    ).resolves.toMatchObject({ data: undefined, status: 204, correlationId });
    expect(fetch).toHaveBeenCalledWith(
      `/api/v1/inventory/${storeId}/${productId}/reorder-threshold`,
      expect.objectContaining({
        method: 'PATCH',
        body: '{"reorderThreshold":8}',
      }),
    );
  });

  it.each([
    [201, false],
    [200, true],
  ] as const)(
    'accepts order creation status %s and replay metadata',
    async (status, replay) => {
      const { fetch, api } = setup();
      const location = `/api/v1/stores/${storeId}/orders/${orderId}`;
      fetch.mockResolvedValueOnce(
        json(orderJson, status, {
          Location: location,
          'Idempotency-Replayed': String(replay),
        }),
      );
      await expect(api.createOrder(cart, 'intent-123')).resolves.toMatchObject({
        status,
        location,
        idempotencyReplayed: replay,
        data: { status: 'confirmed', totalAmount: '24.90' },
      });
      const init = fetch.mock.calls[0]?.[1];
      expect(init?.body).toBe(JSON.stringify(cart));
      expect(new Headers(init?.headers).get('Idempotency-Key')).toBe(
        'intent-123',
      );
      expect(new Headers(init?.headers).get('Content-Type')).toBe(
        'application/json',
      );
    },
  );

  it.each([
    [400, 'validation-failed'],
    [401, 'authentication-required'],
    [403, 'forbidden'],
    [404, 'not-found'],
    [409, 'insufficient-stock'],
  ])(
    'normalizes HTTP %s and preserves validation and correlation metadata',
    async (status, code) => {
      const { fetch, api, onUnauthorized } = setup();
      fetch.mockResolvedValueOnce(
        problem(status, code, { 'X-Correlation-ID': correlationId }),
      );
      await expect(api.listOrders()).rejects.toMatchObject({
        kind: 'http',
        status,
        code,
        correlationId,
        type: `/api/v1/problems/${code}`,
        errors:
          status === 400
            ? { 'items[0].quantity': ['Invalid quantity.'] }
            : undefined,
      });
      expect(fetch).toHaveBeenCalledTimes(1);
      expect(onUnauthorized).toHaveBeenCalledTimes(status === 401 ? 1 : 0);
    },
  );

  it('fails before the request if the session cannot supply an access token', async () => {
    const fetch = vi.fn<typeof globalThis.fetch>();
    const onUnauthorized = vi.fn();
    const api = createApiClient({
      getAccessToken: () => null,
      fetch,
      onUnauthorized,
    });
    await expect(api.getAccount()).rejects.toMatchObject({
      kind: 'authentication',
      status: 401,
    });
    expect(onUnauthorized).toHaveBeenCalledOnce();
    expect(fetch).not.toHaveBeenCalled();
  });

  it('returns a safe fallback for gateway HTML and honors a Retry-After beyond the wait budget', async () => {
    const { fetch, api } = setup();
    fetch.mockResolvedValueOnce(
      new Response('<h1>Internal gateway details</h1>', {
        status: 503,
        headers: {
          'Retry-After': '10',
          'Content-Type': 'text/html',
          'X-Correlation-ID': correlationId,
        },
      }),
    );
    await expect(api.listStores()).rejects.toMatchObject({
      kind: 'http',
      status: 503,
      retryAfterMs: 10000,
      message: 'RetailFlow is temporarily unavailable.',
      correlationId,
    });
    expect(fetch).toHaveBeenCalledOnce();
  });

  it.each([400, 500, 503])(
    'discards unexpected problem text, codes, and fields on HTTP %s',
    async (status) => {
      const { api, fetch } = setup();
      fetch.mockResolvedValueOnce(
        json(
          JSON.stringify({
            status: 409,
            code: 'product-update-conflict',
            detail: 'Database connection string',
            title: 'Internal hostname',
            type: 'https://private.example/problem',
            correlationId,
            errors: { sku: ['Database credentials'] },
          }),
          status,
          {
            'Content-Type': 'application/problem+json',
            'X-Correlation-ID': 'internal account name',
            'Retry-After': '10',
          },
        ),
      );
      const failure = await api.listStores().catch((error: unknown) => error);
      expect(failure).toMatchObject({
        status,
        correlationId,
        code: undefined,
        type: undefined,
        errors: undefined,
      });
      expect(String(failure)).not.toMatch(/Database|Internal|private\.example/);
    },
  );

  it('reports offline before sending either a read or a mutation', async () => {
    const { api, fetch } = setup();
    vi.stubGlobal('navigator', { onLine: false });
    try {
      await expect(api.listStores()).rejects.toMatchObject({ kind: 'offline' });
      await expect(api.createOrder(cart, 'intent-123')).rejects.toMatchObject({
        kind: 'offline',
      });
      expect(fetch).not.toHaveBeenCalled();
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it.each([
    '<html>SPA fallback</html>',
    '{',
    '{"items":[]}',
    '{"items":[],"nextCursor":42}',
  ])(
    'rejects a malformed successful payload without retrying: %s',
    async (payload) => {
      const { fetch, api } = setup();
      fetch.mockResolvedValueOnce(json(payload));
      await expect(api.listStores()).rejects.toMatchObject({
        kind: 'invalid-response',
        status: 200,
      });
      expect(fetch).toHaveBeenCalledOnce();
    },
  );

  it('rejects unsafe integers instead of rounding them', async () => {
    const { fetch, api } = setup();
    fetch.mockResolvedValueOnce(
      json('{"completedOrders":9007199254740993,"completedSalesUsd":1}'),
    );
    await expect(api.getSales(window)).rejects.toMatchObject({
      kind: 'invalid-response',
    });
  });

  it('honors an HTTP-date Retry-After and captures the original token for the bounded read retry', async () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-05-01T00:00:00Z'));
    const { fetch, api, getAccessToken } = setup();
    fetch
      .mockResolvedValueOnce(
        problem(429, 'rate-limit-exceeded', {
          'Retry-After': new Date(Date.now() + 1000).toUTCString(),
        }),
      )
      .mockResolvedValueOnce(json(storesJson));
    const result = api.listStores();
    await vi.advanceTimersByTimeAsync(999);
    expect(fetch).toHaveBeenCalledTimes(1);
    getAccessToken.mockReturnValue('another-session');
    await vi.advanceTimersByTimeAsync(1);
    await expect(result).resolves.toMatchObject({ status: 200 });
    expect(fetch).toHaveBeenCalledTimes(2);
    expect(
      new Headers(fetch.mock.calls[1]?.[1]?.headers).get('Authorization'),
    ).toBe('Bearer session-token');
    expect(getAccessToken).toHaveBeenCalledTimes(1);
  });

  it('retries a failed GET at most once', async () => {
    vi.useFakeTimers();
    const { fetch, api } = setup();
    fetch.mockRejectedValue(new TypeError('fetch failed'));
    const result = expect(api.listStores()).rejects.toMatchObject({
      kind: 'network',
    });
    await vi.advanceTimersByTimeAsync(1000);
    await result;
    expect(fetch).toHaveBeenCalledTimes(2);
  });

  it('never retries a mutation and permits explicit order replay with the same key', async () => {
    const { fetch, api } = setup();
    fetch.mockResolvedValueOnce(
      problem(503, 'service-unavailable', { 'Retry-After': '0' }),
    );
    await expect(
      api.updateReorderThreshold(storeId, productId, 8),
    ).rejects.toMatchObject({ status: 503 });
    expect(fetch).toHaveBeenCalledTimes(1);

    fetch
      .mockRejectedValueOnce(new TypeError('response lost'))
      .mockResolvedValueOnce(json(orderJson));
    await expect(api.createOrder(cart, 'same-intent')).rejects.toBeInstanceOf(
      ApiError,
    );
    expect(fetch).toHaveBeenCalledTimes(2);
    await expect(api.createOrder(cart, 'same-intent')).resolves.toMatchObject({
      status: 200,
    });
    expect(fetch.mock.calls[1]?.[1]?.body).toBe(fetch.mock.calls[2]?.[1]?.body);
    expect(
      new Headers(fetch.mock.calls[2]?.[1]?.headers).get('Idempotency-Key'),
    ).toBe('same-intent');
  });

  it('cancels pending authentication before dispatch and preserves the abort reason', async () => {
    const fetch = vi.fn<typeof globalThis.fetch>();
    const controller = new AbortController();
    const getAccessToken = () => new Promise<string>(() => {});
    const api = createApiClient({ fetch, getAccessToken });
    const result = api.getAccount({ signal: controller.signal });
    controller.abort();
    await expect(result).rejects.toBe(controller.signal.reason);
    expect(fetch).not.toHaveBeenCalled();
  });

  it('cancels an in-flight request and skips the retry', async () => {
    const { fetch, api } = setup();
    const controller = new AbortController();
    const reason = new DOMException('View changed', 'AbortError');
    fetch.mockImplementationOnce(
      async (_, init) =>
        new Promise((_, reject) => {
          init?.signal?.addEventListener(
            'abort',
            () => reject(init.signal?.reason),
            { once: true },
          );
          controller.abort(reason);
        }),
    );
    await expect(
      api.listStores({}, { signal: controller.signal }),
    ).rejects.toBe(reason);
    expect(fetch).toHaveBeenCalledOnce();
  });

  it('cancels the retry delay without dispatching a second request', async () => {
    vi.useFakeTimers();
    const { fetch, api } = setup();
    const controller = new AbortController();
    fetch.mockResolvedValueOnce(
      problem(503, 'service-unavailable', { 'Retry-After': '1' }),
    );
    const result = expect(
      api.listStores({}, { signal: controller.signal }),
    ).rejects.toMatchObject({ name: 'AbortError' });
    await vi.advanceTimersByTimeAsync(10);
    controller.abort();
    await result;
    await vi.advanceTimersByTimeAsync(1000);
    expect(fetch).toHaveBeenCalledOnce();
  });

  it('rejects cross-origin paths, route traversal and invalid idempotency keys', () => {
    expect(() => setup('//another-origin.example/api/v1')).toThrow(
      'same-origin',
    );
    expect(() => setup('/api/../v1')).toThrow('same-origin');
    const { api, fetch } = setup();
    expect(() => api.getStore('../orders')).toThrow('UUID');
    expect(() => api.createOrder(cart, 'unsafe key')).toThrow(
      'Idempotency-Key',
    );
    expect(fetch).not.toHaveBeenCalled();
  });
});
