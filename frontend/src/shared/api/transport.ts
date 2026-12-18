import { parse, stringify } from 'lossless-json';
import { readApiBaseUrl } from '@/shared/config/environment';
import type { Decoder } from './decode';
import { ApiError, httpError, mediaType, safeReference } from './errors';
import { isOnline } from '@/shared/network/connection';

export type ApiClientOptions = {
  baseUrl?: string;
  getAccessToken: (
    signal?: AbortSignal,
  ) => string | null | Promise<string | null>;
  onUnauthorized?: (error: ApiError) => void;
  fetch?: typeof fetch;
};
export type RequestOptions = { signal?: AbortSignal };
type Query = Readonly<Record<string, string | number | boolean | undefined>>;
export type ApiResponse<T> = {
  data: T;
  status: number;
  correlationId: string | null;
  location: string | null;
  idempotencyReplayed: boolean | null;
};
type Request<T> = {
  path: string;
  method?: 'POST' | 'PATCH';
  query?: Query;
  body?: object;
  idempotencyKey?: string;
  statuses?: readonly number[];
  decode: Decoder<T>;
};
const retryableStatuses = new Set([408, 429, 500, 502, 503, 504]);
const maxRetryDelayMs = 2000;
const defaultRetryDelayMs = 250;

async function withAbort<T>(
  task: Promise<T>,
  signal?: AbortSignal,
): Promise<T> {
  if (!signal) return task;
  let onAbort: (() => void) | undefined;
  const abort = new Promise<never>((_, reject) => {
    onAbort = () => reject(signal.reason);
    if (signal.aborted) onAbort();
    else signal.addEventListener('abort', onAbort, { once: true });
  });
  try {
    return await Promise.race([task, abort]);
  } finally {
    if (onAbort) signal.removeEventListener('abort', onAbort);
  }
}

async function waitBeforeRetry(delay: number, signal?: AbortSignal) {
  let timer: ReturnType<typeof setTimeout> | undefined;
  try {
    await withAbort(
      new Promise<void>((resolve) => {
        timer = setTimeout(resolve, delay);
      }),
      signal,
    );
  } finally {
    clearTimeout(timer);
  }
}

export function createTransport(options: ApiClientOptions) {
  const baseUrl = readApiBaseUrl(
    options.baseUrl ?? import.meta.env.VITE_API_BASE_URL,
  );
  const fetchRequest = options.fetch ?? globalThis.fetch;

  function unauthorized(error: ApiError): never {
    options.onUnauthorized?.(error);
    throw error;
  }

  return async function request<T>(
    endpoint: Request<T>,
    { signal }: RequestOptions = {},
  ): Promise<ApiResponse<T>> {
    signal?.throwIfAborted();
    let token: string | null;
    try {
      token = await withAbort(
        Promise.resolve(options.getAccessToken(signal)),
        signal,
      );
    } catch {
      signal?.throwIfAborted();
      throw new ApiError(
        'authentication',
        'Could not obtain a RetailFlow access token.',
      );
    }
    signal?.throwIfAborted();
    if (!token) {
      unauthorized(
        new ApiError('authentication', 'Sign in to continue.', {
          status: 401,
          code: 'authentication-required',
        }),
      );
    }

    const params = new URLSearchParams();
    for (const [key, value] of Object.entries(endpoint.query ?? {})) {
      if (value !== undefined) params.set(key, String(value));
    }
    const url = `${baseUrl}${endpoint.path}${params.size ? `?${params}` : ''}`;
    const headers = new Headers({
      Accept: 'application/json, application/problem+json',
      Authorization: `Bearer ${token}`,
    });
    const body =
      endpoint.body === undefined ? undefined : stringify(endpoint.body);
    if (body !== undefined) headers.set('Content-Type', 'application/json');
    if (endpoint.idempotencyKey !== undefined)
      headers.set('Idempotency-Key', endpoint.idempotencyKey);

    const method = endpoint.method ?? 'GET';
    const init: RequestInit = {
      method,
      headers,
      body,
      signal,
      credentials: 'omit',
      mode: 'same-origin',
      redirect: 'error',
    };

    async function attempt(): Promise<ApiResponse<T>> {
      signal?.throwIfAborted();
      if (!isOnline())
        throw new ApiError(
          'offline',
          'You’re offline. Reconnect and try again.',
        );
      let response: Response;
      try {
        response = await fetchRequest(url, init);
      } catch {
        signal?.throwIfAborted();
        throw new ApiError('network', 'Could not reach RetailFlow.');
      }
      signal?.throwIfAborted();
      if (!response.ok) throw await httpError(response, signal);

      const correlationId =
        safeReference(response.headers.get('X-Correlation-ID')) ?? null;
      const invalidResponse = () =>
        new ApiError(
          'invalid-response',
          'RetailFlow returned an unexpected response.',
          {
            status: response.status,
            correlationId: correlationId ?? undefined,
          },
        );
      if (!(endpoint.statuses ?? [200]).includes(response.status))
        throw invalidResponse();

      let data: T;
      if (response.status === 204) {
        data = endpoint.decode(undefined);
      } else {
        if (mediaType(response) !== 'application/json') throw invalidResponse();
        let json: string;
        try {
          json = await response.text();
        } catch {
          signal?.throwIfAborted();
          throw new ApiError(
            'network',
            'The RetailFlow response was interrupted.',
            {
              status: response.status,
              correlationId: correlationId ?? undefined,
            },
          );
        }
        signal?.throwIfAborted();
        try {
          data = endpoint.decode(parse(json));
        } catch {
          throw invalidResponse();
        }
      }
      const replayed = response.headers.get('Idempotency-Replayed');
      return {
        data,
        status: response.status,
        correlationId,
        location: response.headers.get('Location'),
        idempotencyReplayed:
          replayed === 'true' ? true : replayed === 'false' ? false : null,
      };
    }

    try {
      try {
        return await attempt();
      } catch (error) {
        signal?.throwIfAborted();
        if (
          !(error instanceof ApiError) ||
          !isOnline() ||
          method !== 'GET' ||
          (error.kind !== 'network' &&
            !retryableStatuses.has(error.status ?? 0))
        )
          throw error;
        const delay = error.retryAfterMs ?? defaultRetryDelayMs;
        if (delay > maxRetryDelayMs) throw error;
        await waitBeforeRetry(delay, signal);
        return await attempt();
      }
    } catch (error) {
      signal?.throwIfAborted();
      if (error instanceof ApiError && error.status === 401)
        unauthorized(error);
      throw error;
    }
  };
}
