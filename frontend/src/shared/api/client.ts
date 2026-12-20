import { LosslessNumber } from 'lossless-json';
import * as contract from './contracts';
import type {
  CatalogQuery,
  CreateOrderRequest,
  CreateProductRequest,
  CreateStoreRequest,
  DailyOrdersQuery,
  InventoryAdjustmentRequest,
  InventoryQuery,
  MovementQuery,
  OrderQuery,
  ProductQuery,
  SalesWindow,
  StockQuery,
  StoreQuery,
  TopProductsQuery,
  UpdateProductRequest,
  UpdateStoreRequest,
} from './contracts';
import { list } from './decode';
import { isResourceId } from './resourceId';
import { createTransport } from './transport';
import type { ApiClientOptions, RequestOptions } from './transport';

export { ApiError } from './errors';
export type {
  ApiClientOptions,
  ApiResponse,
  RequestOptions,
} from './transport';
export type {
  Account,
  DashboardOperations,
  CatalogQuery,
  CreateOrderRequest,
  CreateStoreRequest,
  DailyOrdersQuery,
  InventoryAdjustmentRequest,
  InventoryQuery,
  MovementQuery,
  Order,
  OrderQuery,
  OrderStatus,
  OrderSummary,
  Page,
  Sales,
  SalesWindow,
  StockQuery,
  StoreQuery,
  Store,
  TopProductsQuery,
  UpdateStoreRequest,
} from './contracts';

const uuid = (value: string) => {
  if (!isResourceId(value)) {
    throw new TypeError('Expected a RetailFlow resource UUID.');
  }
  return value;
};

export function createApiClient(options: ApiClientOptions) {
  const request = createTransport(options);

  return {
    getAccount: (options?: RequestOptions) =>
      request({ path: '/users/me', decode: contract.account }, options),
    acceptInvitation: (options?: RequestOptions) =>
      request(
        {
          path: '/users/onboarding',
          method: 'POST',
          decode: contract.onboarding,
        },
        options,
      ),
    listStores: (query: StoreQuery = {}, options?: RequestOptions) =>
      request(
        { path: '/stores', query, decode: contract.page(contract.store) },
        options,
      ),
    getStore: (storeId: string, options?: RequestOptions) =>
      request(
        { path: `/stores/${uuid(storeId)}`, decode: contract.store },
        options,
      ),
    createStore: (body: CreateStoreRequest, options?: RequestOptions) =>
      request(
        {
          path: '/stores',
          method: 'POST',
          body,
          statuses: [201],
          decode: contract.store,
        },
        options,
      ),
    updateStore: (
      storeId: string,
      body: UpdateStoreRequest,
      options?: RequestOptions,
    ) =>
      request(
        {
          path: `/stores/${uuid(storeId)}`,
          method: 'PATCH',
          body,
          decode: contract.store,
        },
        options,
      ),
    listAdminProducts: (query: ProductQuery = {}, options?: RequestOptions) =>
      request(
        {
          path: '/products',
          query,
          decode: contract.page(contract.productListItem),
        },
        options,
      ),
    getAdminProduct: (productId: string, options?: RequestOptions) =>
      request(
        {
          path: `/products/${uuid(productId)}`,
          decode: contract.productDetails,
        },
        options,
      ),
    createProduct: (
      { unitPrice, ...body }: CreateProductRequest,
      options?: RequestOptions,
    ) =>
      request(
        {
          path: '/products',
          method: 'POST',
          body: { ...body, unitPrice: new LosslessNumber(unitPrice) },
          statuses: [201],
          decode: contract.productDetails,
        },
        options,
      ),
    updateProduct: (
      productId: string,
      { unitPrice, ...body }: UpdateProductRequest,
      options?: RequestOptions,
    ) =>
      request(
        {
          path: `/products/${uuid(productId)}`,
          method: 'PATCH',
          body:
            unitPrice === undefined
              ? body
              : { ...body, unitPrice: new LosslessNumber(unitPrice) },
          decode: contract.productDetails,
        },
        options,
      ),
    listProducts: (
      storeId: string,
      query: CatalogQuery = {},
      options?: RequestOptions,
    ) =>
      request(
        {
          path: `/stores/${uuid(storeId)}/products`,
          query,
          decode: contract.page(contract.productListItem),
        },
        options,
      ),
    getProduct: (
      storeId: string,
      productId: string,
      options?: RequestOptions,
    ) =>
      request(
        {
          path: `/stores/${uuid(storeId)}/products/${uuid(productId)}`,
          decode: contract.product,
        },
        options,
      ),
    listInventory: (
      storeId: string,
      query: InventoryQuery = {},
      options?: RequestOptions,
    ) =>
      request(
        {
          path: `/stores/${uuid(storeId)}/inventory`,
          query,
          decode: contract.page(contract.inventoryListItem),
        },
        options,
      ),
    getInventory: (
      storeId: string,
      productId: string,
      options?: RequestOptions,
    ) =>
      request(
        {
          path: `/stores/${uuid(storeId)}/inventory/${uuid(productId)}`,
          decode: contract.inventoryBalance,
        },
        options,
      ),
    listLowStock: (query: StockQuery, options?: RequestOptions) =>
      request(
        {
          path: '/inventory/low-stock',
          query,
          decode: contract.page(contract.inventoryListItem),
        },
        options,
      ),
    listReplenishment: (query: StockQuery, options?: RequestOptions) =>
      request(
        {
          path: '/inventory/replenishment',
          query,
          decode: contract.page(contract.replenishmentItem),
        },
        options,
      ),
    updateReorderThreshold: (
      storeId: string,
      productId: string,
      reorderThreshold: number,
      options?: RequestOptions,
    ) =>
      request(
        {
          path: `/inventory/${uuid(storeId)}/${uuid(productId)}/reorder-threshold`,
          method: 'PATCH',
          body: { reorderThreshold },
          statuses: [204],
          decode: () => undefined,
        },
        options,
      ),
    adjustInventory: (
      body: InventoryAdjustmentRequest,
      options?: RequestOptions,
    ) =>
      request(
        {
          path: '/inventory/adjustments',
          method: 'POST',
          body,
          statuses: [201],
          decode: contract.movement,
        },
        options,
      ),
    listInventoryMovements: (query: MovementQuery, options?: RequestOptions) =>
      request(
        {
          path: '/inventory/movements',
          query,
          decode: contract.page(contract.movement),
        },
        options,
      ),
    getInventoryMovement: (
      storeId: string,
      movementId: string,
      options?: RequestOptions,
    ) =>
      request(
        {
          path: `/stores/${uuid(storeId)}/inventory-movements/${uuid(movementId)}`,
          decode: contract.movement,
        },
        options,
      ),
    listOrders: (query: OrderQuery = {}, options?: RequestOptions) =>
      request(
        {
          path: '/orders',
          query,
          decode: contract.page(contract.orderSummary),
        },
        options,
      ),
    getOrderById: (orderId: string, options?: RequestOptions) =>
      request(
        { path: `/orders/${uuid(orderId)}`, decode: contract.order },
        options,
      ),
    getOrder: (storeId: string, orderId: string, options?: RequestOptions) =>
      request(
        {
          path: `/stores/${uuid(storeId)}/orders/${uuid(orderId)}`,
          decode: contract.order,
        },
        options,
      ),
    getOrderEvents: (orderId: string, options?: RequestOptions) =>
      request(
        {
          path: `/orders/${uuid(orderId)}/events`,
          decode: contract.orderHistory,
        },
        options,
      ),
    createOrder: (
      body: CreateOrderRequest,
      idempotencyKey: string,
      options?: RequestOptions,
    ) => {
      if (
        !idempotencyKey ||
        idempotencyKey.length > 128 ||
        /[^a-z0-9._-]/i.test(idempotencyKey)
      ) {
        throw new TypeError('Expected a valid order Idempotency-Key.');
      }
      return request(
        {
          path: '/orders',
          method: 'POST',
          body: {
            storeId: body.storeId,
            items: body.items.map(({ productId, quantity }) => ({
              productId,
              quantity,
            })),
          },
          idempotencyKey,
          statuses: [200, 201],
          decode: contract.order,
        },
        options,
      );
    },
    confirmOrder: (orderId: string, options?: RequestOptions) =>
      request(
        {
          path: `/orders/${uuid(orderId)}/confirm`,
          method: 'POST',
          decode: contract.order,
        },
        options,
      ),
    cancelOrder: (orderId: string, options?: RequestOptions) =>
      request(
        {
          path: `/orders/${uuid(orderId)}/cancel`,
          method: 'POST',
          decode: contract.order,
        },
        options,
      ),
    getSales: (query: SalesWindow, options?: RequestOptions) =>
      request(
        {
          path: '/analytics/sales',
          query: { ...query, storeIds: query.storeIds.join(',') },
          decode: contract.sales,
        },
        options,
      ),
    getDashboardOperations: (
      storeIds: readonly string[],
      options?: RequestOptions,
    ) =>
      request(
        {
          path: '/analytics/operations',
          query: { storeIds: storeIds.join(',') },
          decode: contract.dashboardOperations,
        },
        options,
      ),
    getTopProducts: (query: TopProductsQuery, options?: RequestOptions) =>
      request(
        {
          path: '/analytics/top-products',
          query: { ...query, storeIds: query.storeIds.join(',') },
          decode: list(contract.topProduct),
        },
        options,
      ),
    getDailySales: (query: DailyOrdersQuery, options?: RequestOptions) =>
      request(
        {
          path: '/analytics/daily-sales',
          query: { ...query, storeIds: query.storeIds.join(',') },
          decode: list(contract.dailySales),
        },
        options,
      ),
    getDailyOrders: (query: DailyOrdersQuery, options?: RequestOptions) =>
      request(
        {
          path: '/analytics/daily-orders',
          query: { ...query, storeIds: query.storeIds.join(',') },
          decode: list(contract.dailyOrder),
        },
        options,
      ),
    summarizeStoreOrders: (body: SalesWindow, options?: RequestOptions) =>
      request(
        {
          path: '/analytics/orders/summary',
          method: 'POST',
          body,
          decode: list(contract.storeOrderSummary),
        },
        options,
      ),
  };
}

export type ApiClient = ReturnType<typeof createApiClient>;
