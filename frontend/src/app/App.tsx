import { scopedPath, useStoreScope } from '@/features/stores/storeScope';
import { PageHeading } from '@/shared/ui/PageHeading';
import { ConnectionNotice } from '@/shared/ui/requestFeedback';
import { RouteFailure } from './RouteFailure';
import styles from '@/shared/ui/page.module.css';
import {
  createBrowserRouter,
  Link,
  Navigate,
  RouterProvider,
  useLocation,
} from 'react-router';
import {
  AuthCallback,
  RequireSession,
  SignedOutPage,
  SignInPage,
} from './AuthRoutes';

function NotFound() {
  const { scope } = useStoreScope();
  return (
    <>
      <PageHeading
        title="Page not found"
        description="The requested page could not be found."
      />
      <Link className={styles.link} to={scopedPath('/', scope)}>
        Return to Overview
      </Link>
    </>
  );
}

function OverviewRedirect() {
  const { search } = useLocation();
  return <Navigate replace to={{ pathname: '/', search }} />;
}

const router = createBrowserRouter([
  { path: '/sign-in', Component: SignInPage, ErrorBoundary: RouteFailure },
  {
    path: '/auth/callback',
    Component: AuthCallback,
    ErrorBoundary: RouteFailure,
  },
  {
    path: '/signed-out',
    Component: SignedOutPage,
    ErrorBoundary: RouteFailure,
  },
  {
    Component: RequireSession,
    ErrorBoundary: RouteFailure,
    HydrateFallback: () => (
      <main aria-busy="true">
        <p role="status">Loading RetailFlow…</p>
      </main>
    ),
    children: [
      {
        lazy: async () => ({
          Component: (await import('./AppShell')).AppShell,
        }),
        children: [
          {
            index: true,
            lazy: async () => ({
              Component: (await import('@/features/dashboard/OverviewPage'))
                .OverviewPage,
            }),
          },
          { path: 'overview', Component: OverviewRedirect },
          {
            path: 'stores',
            lazy: async () => ({
              Component: (await import('@/features/stores/StoresPage'))
                .StoresPage,
            }),
          },
          {
            path: 'stores/:storeId',
            lazy: async () => ({
              Component: (await import('@/features/stores/StoreDetailsPage'))
                .StoreDetailsPage,
            }),
          },
          {
            path: 'products',
            lazy: async () => ({
              Component: (await import('@/features/catalog/ProductsPage'))
                .ProductsPage,
            }),
          },
          {
            path: 'inventory',
            lazy: async () => ({
              Component: (await import('@/features/inventory/InventoryPage'))
                .InventoryPage,
            }),
          },
          {
            path: 'inventory/movements',
            lazy: async () => ({
              Component: (
                await import('@/features/inventory/MovementHistoryPage')
              ).MovementHistoryPage,
            }),
          },
          {
            path: 'orders',
            lazy: async () => ({
              Component: (await import('@/features/dashboard/OrdersPage'))
                .OrdersPage,
            }),
          },
          {
            path: 'orders/new',
            lazy: async () => ({
              Component: (await import('@/features/orders/CreateOrderPage'))
                .CreateOrderPage,
            }),
          },
          {
            path: 'orders/:orderId',
            lazy: async () => ({
              Component: (await import('@/features/orders/OrderDetailsPage'))
                .OrderDetailsPage,
            }),
          },
          {
            path: 'analytics',
            lazy: async () => ({
              Component: (await import('@/features/analytics/AnalyticsPage'))
                .AnalyticsPage,
            }),
          },
          { path: '*', Component: NotFound },
        ],
      },
    ],
  },
]);

export function App() {
  return (
    <>
      <ConnectionNotice />
      <RouterProvider router={router} />
    </>
  );
}
