import {
  boolean,
  integer,
  isRecord,
  list,
  nullable,
  object,
  oneOf,
  text,
  usd,
} from './decode';
import type { Decoder } from './decode';

export type Page<T> = { items: T[]; nextCursor: string | null };
export type Pagination = { cursor?: string; limit?: number };
export type StoreQuery = Pagination & {
  code?: string;
  search?: string;
  isActive?: boolean;
  sort?: 'code' | '-code';
};
export type CreateStoreRequest = {
  code: string;
  name: string;
  city: string;
  countryCode: string;
  region?: string | null;
};
export type UpdateStoreRequest = Partial<Omit<CreateStoreRequest, 'code'>> & {
  isActive?: boolean;
};
export type ProductSort = 'sku' | '-sku' | 'name' | '-name';
export type ProductQuery = Pagination & {
  search?: string;
  isActive?: boolean;
  sort?: ProductSort;
};
export type CatalogQuery = ProductQuery & { sku?: string };
export type CreateProductRequest = {
  sku: string;
  name: string;
  description?: string | null;
  unitPrice: string;
};
export type UpdateProductRequest = Partial<
  Omit<CreateProductRequest, 'sku'>
> & {
  isActive?: boolean;
};
export type InventoryQuery = Pagination & {
  sku?: string;
  search?: string;
  sort?: 'sku' | '-sku' | 'name' | '-name';
};
export type StockQuery = InventoryQuery & {
  storeId: string;
  productId?: string;
};
export type MovementQuery = Pagination & {
  storeId: string;
  productId?: string;
  orderId?: string;
  kind?: ReturnType<typeof movementKind>;
  occurredFrom?: string;
  occurredBefore?: string;
  sort?: 'occurredAt' | '-occurredAt';
};
export type OrderQuery = Pagination & {
  storeId?: string;
  status?: OrderStatus;
  createdFrom?: string;
  createdBefore?: string;
  sort?: 'createdAt' | '-createdAt';
};
export type SalesWindow = {
  storeIds: readonly string[];
  from: string;
  to: string;
};
export type TopProductsQuery = SalesWindow & { limit?: number };
export type DailyOrdersQuery = SalesWindow & { includeEmpty?: boolean };
export type CreateOrderRequest = {
  storeId: string;
  items: readonly { productId: string; quantity: number }[];
};
export type InventoryAdjustmentRequest = {
  storeId: string;
  productId: string;
  quantityDelta: number;
} & (
  | { kind: 'receipt'; reason: string }
  | { kind: 'correction'; reasonCode: string }
);

export const page = <T>(item: Decoder<T>): Decoder<Page<T>> =>
  object({ items: list(item), nextCursor: nullable(text) });

const permission = oneOf(
  'storeRead',
  'orderWrite',
  'inventoryWrite',
  'inventoryAuditRead',
);
const membership = object({
  userId: text,
  storeId: text,
  role: oneOf('viewer', 'associate', 'manager'),
  grantedAt: text,
  permissions: list(permission),
});

export const onboarding = object({
  status: oneOf('pending', 'verifyEmail', 'completeProfile'),
});
export const account = object({
  emailVerified: (value: unknown) =>
    value === undefined ? null : boolean(value),
  id: text,
  createdAt: text,
  isAdmin: boolean,
  globalStorePermissions: list(permission),
  memberships: list(membership),
});
export const store = object({
  id: text,
  code: text,
  name: text,
  city: text,
  region: nullable(text),
  countryCode: text,
  isActive: boolean,
  createdAt: text,
  updatedAt: text,
});
const productSummary = { id: text, sku: text, name: text };
export const product = object(productSummary);
const productPricing = {
  ...productSummary,
  unitPrice: usd,
  currency: oneOf('USD'),
  isActive: boolean,
};
export const productListItem = object(productPricing);
export const productDetails = object({
  ...productPricing,
  description: nullable(text),
  createdAt: text,
  updatedAt: text,
});
export type ProductDetails = ReturnType<typeof productDetails>;

const stockBalance = {
  storeId: text,
  productId: text,
  sku: text,
  onHand: integer,
  reserved: integer,
  available: integer,
};
export const inventoryBalance = object({
  ...stockBalance,
  updatedAt: nullable(text),
  reorderThreshold: nullable(integer),
  isLowStock: boolean,
});
export const inventoryListItem = object({
  ...stockBalance,
  updatedAt: text,
  reorderThreshold: integer,
  isLowStock: boolean,
  name: text,
  unitPrice: usd,
  currency: oneOf('USD'),
  isActive: boolean,
});
export type InventoryListItem = ReturnType<typeof inventoryListItem>;
export const replenishmentItem = object({
  ...stockBalance,
  name: text,
  isActive: boolean,
  reorderThreshold: integer,
  availableShortfall: integer,
  physicalShortfall: integer,
  reservationShortfall: integer,
  suggestedReplenishment: integer,
});

const userActor = object({ kind: oneOf('user'), userId: text });
const workerActor = object({ kind: oneOf('worker'), name: text });
const movementActor = (value: unknown) =>
  isRecord(value) && value.kind === 'user'
    ? userActor(value)
    : workerActor(value);
const snapshot = object({
  onHand: integer,
  reserved: integer,
  available: integer,
});
const movementKind = oneOf(
  'receipt',
  'correction',
  'reserve',
  'confirm',
  'cancel',
  'expire',
);
export const movement = object({
  id: text,
  storeId: text,
  productId: text,
  sku: text,
  orderId: nullable(text),
  kind: movementKind,
  actor: movementActor,
  occurredAt: text,
  correlationId: text,
  reason: nullable(text),
  reasonCode: nullable(text),
  onHandDelta: integer,
  reservedDelta: integer,
  before: snapshot,
  after: snapshot,
});
export type InventoryMovement = ReturnType<typeof movement>;

const orderStatus = oneOf('reserved', 'confirmed', 'cancelled', 'expired');
export type OrderStatus = ReturnType<typeof orderStatus>;
const orderFields = {
  id: text,
  storeId: text,
  status: orderStatus,
  createdAt: text,
  expiresAt: text,
  closedAt: nullable(text),
  totalAmount: usd,
  currency: oneOf('USD'),
};
export const orderSummary = object(orderFields);
export const order = object({
  ...orderFields,
  items: list(
    object({
      productId: text,
      sku: text,
      quantity: integer,
      unitPrice: usd,
      lineTotal: usd,
    }),
  ),
});

export const orderHistory = object({
  orderId: text,
  events: list(
    object({
      sequence: integer,
      eventType: oneOf(
        'order.reserved',
        'order.confirmed',
        'order.cancelled',
        'order.expired',
      ),
      occurredAt: text,
      actor: object({
        kind: oneOf('user', 'worker'),
        userId: nullable(text),
        processName: nullable(text),
      }),
      correlationId: nullable(text),
    }),
  ),
});

export const sales = object({
  completedOrders: integer,
  completedSalesUsd: usd,
});
export const dashboardOperations = object({
  activeReservations: integer,
  lowStock: list(
    object({ ...stockBalance, name: text, reorderThreshold: integer }),
  ),
  hasMoreLowStock: boolean,
});
export const topProduct = object({
  productId: text,
  sku: text,
  name: text,
  unitsSold: integer,
  completedSalesUsd: usd,
});
export const dailySales = object({
  date: text,
  completedOrders: integer,
  completedSalesUsd: usd,
});
const lifecycleCounts = {
  confirmed: integer,
  cancelled: integer,
  expired: integer,
};
export const dailyOrder = object({
  date: text,
  reserved: integer,
  ...lifecycleCounts,
});
export const storeOrderSummary = object({
  storeId: text,
  pending: integer,
  ...lifecycleCounts,
});

export type Account = ReturnType<typeof account>;
export type Order = ReturnType<typeof order>;
export type Sales = ReturnType<typeof sales>;
export type DashboardOperations = ReturnType<typeof dashboardOperations>;
export type Store = ReturnType<typeof store>;
export type OrderSummary = ReturnType<typeof orderSummary>;
export type TopProduct = ReturnType<typeof topProduct>;
export type DailySales = ReturnType<typeof dailySales>;
export type DailyOrder = ReturnType<typeof dailyOrder>;
