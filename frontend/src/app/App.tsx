import { useEffect } from 'react';
import {
  createBrowserRouter,
  Navigate,
  Outlet,
  RouterProvider,
  useLocation,
} from 'react-router';
import type { RouteObject } from 'react-router';
import { ConnectionNotice } from '@/shared/ui/requestFeedback';
import { demoPaths, isPage, samplePaths } from '@/shared/auth/paths';
import { safeReturnPath, signInPath } from '@/shared/auth/returnPath';
import { RouteFailure } from './RouteFailure';
import { PublicLayout } from './public/PublicLayout';
import { Home } from './public/Home';
import { syncMetadata } from './public/metadata';
import { Register, NotFound } from './public/PublicPages';

const allowSample =
  import.meta.env.DEV && import.meta.env.VITE_DEMO_MODE === 'true';

function PageBoundary() {
  const { pathname } = useLocation();
  const missing = !isPage(pathname, allowSample);
  useEffect(() => syncMetadata(pathname, missing), [pathname, missing]);
  if (pathname === '/index.html') return <Navigate replace to="/" />;
  // React Router matches case-insensitively by default. Use the same path
  // rules as the document server before mounting any matched page.
  if (missing) {
    return (
      <PublicLayout>
        <NotFound />
      </PublicLayout>
    );
  }
  return <Outlet />;
}

function LegacyRoute() {
  const { pathname, search, hash } = useLocation();
  if (pathname.replace(/\/+$/, '') === '/sign-in') {
    const params = new URLSearchParams(search);
    return (
      <Navigate
        replace
        to={signInPath(
          params.get('returnTo'),
          params.get('reason') === 'session-expired',
        )}
      />
    );
  }
  return <Navigate replace to={safeReturnPath(pathname + search + hash)} />;
}

const features: RouteObject[] = [
  {
    index: true,
    lazy: async () => ({
      Component: (await import('@/features/dashboard/OverviewPage'))
        .OverviewPage,
    }),
  },

  {
    path: 'stores',
    lazy: async () => ({
      Component: (await import('@/features/stores/StoresPage')).StoresPage,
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
      Component: (await import('@/features/catalog/ProductsPage')).ProductsPage,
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
      Component: (await import('@/features/inventory/MovementHistoryPage'))
        .MovementHistoryPage,
    }),
  },
  {
    path: 'orders',
    lazy: async () => ({
      Component: (await import('@/features/dashboard/OrdersPage')).OrdersPage,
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

  {
    path: 'settings',
    lazy: async () => ({
      Component: (await import('./SettingsPage')).SettingsPage,
    }),
  },
];
function workspace(sample: boolean): RouteObject {
  return {
    path: sample ? '/sample' : '/app',
    lazy: async () => {
      const auth = await import('./AuthRoutes');
      return { Component: sample ? auth.RequireSample : auth.RequireSession };
    },
    children: [
      {
        lazy: async () => ({
          Component: (await import('./AppShell')).AppShell,
        }),
        children: sample
          ? features.filter(
              (route) => route.index || samplePaths.includes('/' + route.path),
            )
          : features,
      },
    ],
  };
}

const router = createBrowserRouter([
  {
    Component: PageBoundary,
    ErrorBoundary: RouteFailure,
    HydrateFallback: () => (
      <main aria-busy="true">
        <p role="status">Loading RetailFlow…</p>
      </main>
    ),
    children: [
      {
        Component: PublicLayout,
        children: [
          { index: true, Component: Home },
          {
            path: '/features',
            lazy: async () => ({
              Component: (await import('./public/Features')).Features,
            }),
          },
          {
            path: '/architecture',
            lazy: async () => ({
              Component: (await import('./public/Architecture')).Architecture,
            }),
          },
          ...demoPaths.map((path) => ({
            path,
            lazy: async () => ({
              Component: (await import('./public/demo/DemoPage')).DemoPage,
            }),
          })),
          { path: '/register', Component: Register },
          {
            path: '/login',
            lazy: async () => ({
              Component: (await import('./AuthRoutes')).SignInPage,
            }),
          },
          { path: '*', Component: LegacyRoute },
        ],
      },
      {
        path: '/auth/callback',
        lazy: async () => ({
          Component: (await import('./AuthRoutes')).AuthCallback,
        }),
      },
      {
        path: '/signed-out',
        lazy: async () => ({
          Component: (await import('./AuthRoutes')).SignedOutPage,
        }),
      },
      workspace(false),
      ...(allowSample ? [workspace(true)] : []),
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
