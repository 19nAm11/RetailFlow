import { isRecord } from './decode';
import { isResourceId } from './resourceId';

export type ApiErrorKind =
  'http' | 'network' | 'offline' | 'authentication' | 'invalid-response';
export type ValidationErrors = Readonly<Record<string, readonly string[]>>;

type ErrorDetails = {
  status?: number;
  code?: string;
  type?: string;
  correlationId?: string;
  errors?: ValidationErrors;
  retryAfterMs?: number;
};

export class ApiError extends Error {
  readonly status?: number;
  readonly code?: string;
  readonly type?: string;
  readonly correlationId?: string;
  readonly errors?: ValidationErrors;
  readonly retryAfterMs?: number;

  constructor(
    readonly kind: ApiErrorKind,
    message: string,
    details: ErrorDetails = {},
  ) {
    super(message);
    this.name = 'ApiError';
    this.status = details.status;
    this.code = details.code;
    this.type = details.type;
    this.correlationId = details.correlationId;
    this.errors = details.errors;
    this.retryAfterMs = details.retryAfterMs;
  }
}

export function retryAfterMs(value: string | null) {
  if (value === null) return undefined;
  if (/^\d+$/.test(value)) return Number(value) * 1000;
  const date = /^[a-z]{3}/i.test(value) ? Date.parse(value) : NaN;
  return Number.isFinite(date) ? Math.max(0, date - Date.now()) : undefined;
}

const problemCodes: Record<number, readonly string[]> = {
  400: ['validation-failed', 'invalid-idempotency-key', 'invalid-cursor'],
  401: ['authentication-required'],
  403: ['forbidden'],
  404: ['not-found'],
  405: ['method-not-allowed'],
  409: [
    'store-code-conflict',
    'store-update-conflict',
    'product-sku-conflict',
    'product-update-conflict',
    'insufficient-stock',
    'inventory-balance-conflict',
    'inventory-update-conflict',
    'idempotency-conflict',
    'order-expiry-reached',
    'order-state-conflict',
    'order-reservation-conflict',
  ],
  413: ['request-too-large'],
  415: ['unsupported-media-type'],
  429: ['rate-limit-exceeded'],
  500: ['internal-error'],
  503: ['service-unavailable'],
};

const safeMessages: Record<number, string> = {
  400: 'Check the information you entered and try again.',
  401: 'Your session has ended. Sign in again to continue.',
  403: 'You don’t have permission to perform this action.',
  404: 'This item could not be found.',
  409: 'The data may have changed. Refresh it before trying again.',
  413: 'This request is too large.',
  415: 'The request format is unsupported.',
  429: 'Too many requests. Wait a moment and try again.',
  503: 'RetailFlow is temporarily unavailable.',
};

export function safeReference(value: unknown) {
  return typeof value === 'string' && isResourceId(value) ? value : undefined;
}

function publicText(value: unknown, maxLength = 600) {
  return typeof value === 'string' &&
    value.length <= maxLength &&
    !/[\p{Cc}\p{Cf}]/u.test(value) &&
    value.trim()
    ? value.trim()
    : undefined;
}

function validationErrors(value: unknown) {
  if (!isRecord(value)) return undefined;
  const entries = Object.entries(value)
    .slice(0, 50)
    .flatMap(([field, messages]) => {
      if (
        !/^(?:\$\.)?[a-zA-Z][a-zA-Z0-9_.[\]]{0,99}$/.test(field) ||
        !Array.isArray(messages)
      )
        return [];
      const cleaned = messages.slice(0, 5).flatMap((message) => {
        const text = publicText(message);
        return text ? [text] : [];
      });
      return cleaned.length ? [[field, cleaned] as const] : [];
    });
  return entries.length ? Object.fromEntries(entries) : undefined;
}

export async function httpError(response: Response, signal?: AbortSignal) {
  let problem: Record<string, unknown> = {};
  if (mediaType(response) === 'application/problem+json') {
    try {
      const value: unknown = await response.json();
      if (isRecord(value)) problem = value;
    } catch {
      signal?.throwIfAborted();
    }
  }

  const status = response.status;
  const code =
    typeof problem.code === 'string' &&
    problemCodes[status]?.includes(problem.code)
      ? problem.code
      : undefined;
  const type = code ? `/api/v1/problems/${code}` : undefined;
  const validation =
    code === 'validation-failed' || code === 'invalid-idempotency-key';
  const detail =
    validation || (status === 409 && code)
      ? publicText(problem.detail)
      : undefined;
  return new ApiError(
    'http',
    detail ??
      safeMessages[status] ??
      'RetailFlow couldn’t complete the request.',
    {
      status,
      code,
      type: type && problem.type === type ? type : undefined,
      correlationId:
        safeReference(response.headers.get('X-Correlation-ID')) ??
        safeReference(problem.correlationId),
      errors: validation ? validationErrors(problem.errors) : undefined,
      retryAfterMs: retryAfterMs(response.headers.get('Retry-After')),
    },
  );
}

export const mediaType = (response: Response) =>
  response.headers.get('Content-Type')?.split(';', 1)[0]?.trim().toLowerCase();
