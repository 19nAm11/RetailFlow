import type { InventoryProduct } from '@/features/inventory/InventoryProductPicker';
import type { CreateOrderRequest } from '@/shared/api/contracts';
import { isRecord } from '@/shared/api/decode';
import { ApiError } from '@/shared/api/errors';
import { isResourceId } from '@/shared/api/resourceId';

export const maxOrderLines = 50;
const maxQuantity = 2_147_483_647;
export type OrderLine = InventoryProduct & { quantity: string };
export type OrderIntent = {
  key: string;
  request: CreateOrderRequest;
  lines: OrderLine[];
  state: 'pending' | 'rejected' | 'conflict';
};

const memory = new Map<string, OrderIntent | null>();
const storageKey = (actorId: string) => `retailflow.order-create.v1.${actorId}`;

function validId(value: unknown): value is string {
  return (
    typeof value === 'string' &&
    isResourceId(value) &&
    value !== '00000000-0000-0000-0000-000000000000'
  );
}

export function readQuantity(value: string): number | undefined {
  const trimmed = value.trim();
  if (!/^\d+$/.test(trimmed)) return undefined;
  const quantity = Number(trimmed);
  return Number.isInteger(quantity) && quantity >= 1 && quantity <= maxQuantity
    ? quantity
    : undefined;
}

export function orderRequest(
  storeId: string,
  lines: OrderLine[],
): CreateOrderRequest | undefined {
  if (!validId(storeId) || !lines.length || lines.length > maxOrderLines)
    return undefined;
  const products = new Set<string>();
  const items: { productId: string; quantity: number }[] = [];
  for (const line of lines) {
    const quantity = readQuantity(line.quantity);
    const productId = line.id.toLowerCase();
    if (!quantity || !validId(productId) || products.has(productId))
      return undefined;
    products.add(productId);
    items.push({ productId, quantity });
  }
  items.sort((left, right) =>
    left.productId.localeCompare(right.productId, 'en-US'),
  );
  return { storeId: storeId.toLowerCase(), items };
}

export function sameOrder(left: CreateOrderRequest, right: CreateOrderRequest) {
  return (
    left.storeId === right.storeId &&
    left.items.length === right.items.length &&
    left.items.every(
      (line, index) =>
        line.productId === right.items[index]?.productId &&
        line.quantity === right.items[index]?.quantity,
    )
  );
}

export function prepareOrder(
  request: CreateOrderRequest,
  lines: OrderLine[],
  previous?: OrderIntent | null,
): OrderIntent {
  const key =
    previous && sameOrder(previous.request, request)
      ? previous.key
      : crypto.randomUUID();
  return { key, request, lines, state: 'pending' };
}

export function orderEstimate(lines: OrderLine[]) {
  if (!lines.length) return undefined;
  let cents = 0n;
  for (const line of lines) {
    const quantity = readQuantity(line.quantity);
    if (quantity === undefined) return undefined;
    cents += BigInt(line.unitPrice.replace('.', '')) * BigInt(quantity);
  }
  return cents;
}

function isLine(value: unknown): value is OrderLine {
  return (
    isRecord(value) &&
    validId(value.id) &&
    typeof value.name === 'string' &&
    typeof value.sku === 'string' &&
    typeof value.unitPrice === 'string' &&
    /^\d{1,10}\.\d{2}$/.test(value.unitPrice) &&
    typeof value.quantity === 'string'
  );
}

function parseIntent(json: string): OrderIntent | null {
  const value: unknown = JSON.parse(json);
  if (
    !isRecord(value) ||
    !isRecord(value.request) ||
    !validId(value.request.storeId) ||
    typeof value.key !== 'string' ||
    !isResourceId(value.key) ||
    !Array.isArray(value.lines) ||
    !value.lines.every(isLine) ||
    !['pending', 'rejected', 'conflict'].includes(String(value.state))
  )
    return null;
  const request = orderRequest(value.request.storeId, value.lines);
  if (!request || JSON.stringify(request) !== JSON.stringify(value.request))
    return null;
  const state =
    value.state === 'pending' || value.state === 'conflict'
      ? value.state
      : 'rejected';
  return { key: value.key, request, lines: value.lines, state };
}

export function readOrderIntent(actorId: string) {
  if (memory.has(actorId)) return memory.get(actorId) ?? null;
  try {
    const raw = window.sessionStorage.getItem(storageKey(actorId));
    return raw ? parseIntent(raw) : null;
  } catch {
    return null;
  }
}

export function rememberOrderIntent(
  actorId: string,
  intent: OrderIntent | null,
) {
  memory.set(actorId, intent);
  try {
    if (intent)
      window.sessionStorage.setItem(
        storageKey(actorId),
        JSON.stringify(intent),
      );
    else window.sessionStorage.removeItem(storageKey(actorId));
  } catch {
    // Keep recovery available during this SPA session when browser storage is unavailable.
  }
}

export function orderFailureState(
  error: unknown,
  recovering: boolean,
): OrderIntent['state'] {
  if (!(error instanceof ApiError)) return 'pending';
  if (error.code === 'idempotency-conflict') return 'conflict';
  if (error.code === 'insufficient-stock') return 'rejected';
  if (recovering) return 'pending';
  if (error.kind === 'offline') return 'rejected';
  return [
    'validation-failed',
    'invalid-idempotency-key',
    'forbidden',
    'request-too-large',
    'unsupported-media-type',
    'rate-limit-exceeded',
  ].some((code) => code === error.code)
    ? 'rejected'
    : 'pending';
}
