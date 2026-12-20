import * as Menu from '@radix-ui/react-dropdown-menu';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import {
  Bell,
  ChevronDown,
  ChevronRight,
  CircleHelp,
  Menu as MenuIcon,
  Store,
  UserRound,
  Warehouse,
} from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import { NavLink, Outlet, useLocation, useNavigate } from 'react-router';
import {
  scopedPath,
  storeName,
  stores,
  useStoreScope,
} from '@/features/stores/storeScope';
import type { StoreScope } from '@/features/stores/storeScope';
import { useAccessibleStores } from '@/features/stores/useAccessibleStores';
import { isResourceId } from '@/shared/api/resourceId';
import { signOut, useSession } from '@/shared/auth/session';
import { Button, SelectField } from '@/shared/ui/controls';
import { Dialog } from '@/shared/ui/Dialog';
import { Notice } from '@/shared/ui/feedback';
import { ToastProvider } from '@/shared/ui/ToastProvider';
import { navigation } from './navigation';
import styles from './shell.module.css';

function Brand() {
  return (
    <div className={styles.brand}>
      <span>
        <Warehouse aria-hidden="true" size={20} />
      </span>{' '}
      RetailFlow
    </div>
  );
}

function Navigation({
  scope,
  liveStoreId,
  onNavigate,
}: {
  scope: StoreScope;
  liveStoreId?: string;
  onNavigate?: (path: string) => void;
}) {
  const base = useSession().kind === 'demo' ? '/sample' : '/app';
  return (
    <nav className={styles.navigation} aria-label="Workspace">
      <p>Workspace</p>
      <ul>
        {navigation.map(({ path, label, icon: Icon }) => (
          <li key={path}>
            <NavLink
              end={
                path !== '/stores' &&
                path !== '/inventory' &&
                path !== '/orders'
              }
              to={scopedPath(
                path === '/' ? base : base + path,
                liveStoreId &&
                  [
                    '/',
                    '/inventory',
                    '/products',
                    '/orders',
                    '/analytics',
                  ].includes(path)
                  ? liveStoreId
                  : scope,
              )}
              onClick={(event) => {
                if (
                  !event.defaultPrevented &&
                  event.button === 0 &&
                  !event.metaKey &&
                  !event.ctrlKey &&
                  !event.shiftKey &&
                  !event.altKey
                )
                  onNavigate?.(path);
              }}
            >
              <Icon size={18} aria-hidden="true" />
              {label}
            </NavLink>
          </li>
        ))}
      </ul>
    </nav>
  );
}

function WorkspaceHelp({ live = false }: { live?: boolean }) {
  return (
    <Dialog
      trigger={
        <Button variant="ghost" className={styles.helpButton}>
          <CircleHelp size={18} aria-hidden="true" /> Workspace guide
        </Button>
      }
      title="Workspace guide"
      description={
        live
          ? 'This view uses the stores available to your account.'
          : 'This view uses sample data so you can explore RetailFlow.'
      }
    >
      <Notice>
        {live
          ? 'Use Stores to find a location, or choose a store on Overview to see its sales, holds, and low-stock products.'
          : 'Choose a sample store to narrow inventory, orders, and analytics.'}
      </Notice>
    </Dialog>
  );
}

function UserMenu({
  scope,
  clearStore,
  scoped = scope !== 'all',
  clearStoreLabel = 'Show all stores',
}: {
  scope: StoreScope;
  clearStore: () => void;
  scoped?: boolean;
  clearStoreLabel?: string;
}) {
  const { pathname } = useLocation();
  const navigate = useNavigate();
  const moved = useRef(false);
  const session = useSession();
  const name = session.kind === 'authenticated' ? session.name : 'Alex Morgan';
  const role =
    session.kind === 'authenticated'
      ? session.account.isAdmin
        ? 'Administrator'
        : 'RetailFlow account'
      : 'Operations manager';
  return (
    <Menu.Root>
      <Menu.Trigger asChild>
        <Button
          variant="ghost"
          className={styles.userButton}
          aria-label={`User menu for ${name}`}
        >
          <span className={styles.avatar} aria-hidden="true">
            <UserRound size={18} />
          </span>
          <span className={styles.userName}>{name}</span>
          <ChevronDown size={14} aria-hidden="true" />
        </Button>
      </Menu.Trigger>
      <Menu.Portal>
        <Menu.Content
          align="end"
          sideOffset={8}
          collisionPadding={12}
          className={styles.userMenu}
          onCloseAutoFocus={(event) => {
            if (moved.current) event.preventDefault();
            moved.current = false;
          }}
        >
          <Menu.Label className={styles.menuLabel}>
            <strong>{name}</strong>
            <span>{role}</span>
          </Menu.Label>
          <Menu.Separator className={styles.menuSeparator} />
          <Menu.Item
            className={styles.menuItem}
            onSelect={() => {
              const directory =
                session.kind === 'demo' ? '/sample/stores' : '/app/stores';
              moved.current = pathname !== directory;
              if (moved.current) void navigate(scopedPath(directory, scope));
            }}
          >
            Store directory
          </Menu.Item>
          <Menu.Item
            className={styles.menuItem}
            disabled={!scoped}
            onSelect={clearStore}
          >
            {clearStoreLabel}
          </Menu.Item>
          {session.kind === 'authenticated' && (
            <>
              <Menu.Item
                className={styles.menuItem}
                onSelect={() => {
                  moved.current = pathname !== '/app/settings';
                  if (moved.current) void navigate('/app/settings');
                }}
              >
                Settings
              </Menu.Item>
              <Menu.Separator className={styles.menuSeparator} />
              <Menu.Item
                className={styles.menuItem}
                onSelect={() => void signOut()}
              >
                Sign out
              </Menu.Item>
            </>
          )}
        </Menu.Content>
      </Menu.Portal>
    </Menu.Root>
  );
}

export function AppShell() {
  const [queries] = useState(
    () =>
      new QueryClient({
        defaultOptions: {
          queries: {
            networkMode: 'always',
            retry: false,
            refetchOnWindowFocus: false,
            refetchOnReconnect: false,
          },
        },
      }),
  );
  return (
    <QueryClientProvider client={queries}>
      <ToastProvider>
        <WorkspaceLayout />
      </ToastProvider>
    </QueryClientProvider>
  );
}

function WorkspaceLayout() {
  const { pathname } = useLocation();
  const { scope, setScope } = useStoreScope();
  const session = useSession();
  const [drawerOpen, setDrawerOpen] = useState(false);
  const drawerNavigated = useRef(false);
  const previousPath = useRef(pathname);
  const main = useRef<HTMLElement>(null);
  const sidebar = useRef<HTMLElement>(null);
  const currentPath =
    pathname.replace(/^\/(?:app|sample)(?=\/|$)/, '').replace(/\/+$/, '') ||
    '/';
  const liveOverview = session.kind === 'authenticated' && currentPath === '/';
  const storeRoute =
    currentPath === '/stores' || currentPath.startsWith('/stores/');
  const liveStores = session.kind === 'authenticated' && storeRoute;
  const liveProducts =
    session.kind === 'authenticated' && currentPath === '/products';
  const liveInventory =
    session.kind === 'authenticated' && currentPath === '/inventory';
  const movementHistory = currentPath === '/inventory/movements';
  const createOrder = currentPath === '/orders/new';
  const liveOrders =
    session.kind === 'authenticated' && currentPath === '/orders';
  const liveAnalytics =
    session.kind === 'authenticated' && currentPath === '/analytics';
  const orderDetails = currentPath.startsWith('/orders/') && !createOrder;
  const livePage = session.kind === 'authenticated';
  // The sign-in or approval card has unmounted. Announce the newly available
  // workspace without stealing focus from a control or a route dialog.
  useEffect(() => {
    if (livePage && document.activeElement === document.body) {
      (main.current?.querySelector('h1') ?? main.current)?.focus();
    }
  }, [livePage]);
  const showHeaderStorePicker =
    currentPath !== '/settings' &&
    !liveStores &&
    !liveProducts &&
    !movementHistory &&
    !createOrder &&
    !orderDetails;
  const liveStorePicker =
    liveOverview || liveInventory || liveOrders || liveAnalytics;
  const { directory, selectedId, selectedStore, selectStore } =
    useAccessibleStores(liveStorePicker);
  const liveStoreId =
    session.kind === 'authenticated'
      ? isResourceId(selectedId)
        ? selectedId
        : 'all'
      : undefined;
  let unscopedLabel = 'All stores';
  if (liveStorePicker) {
    if (directory.isPending) unscopedLabel = 'Loading stores…';
    else if (directory.isError) unscopedLabel = 'Stores unavailable';
    else if (liveInventory) unscopedLabel = 'Select a store';
    else unscopedLabel = 'All accessible stores';
  }
  const currentStoreName = !liveStorePicker
    ? storeName(scope)
    : (selectedStore?.name ??
      (selectedId === 'all' ? unscopedLabel : 'Unavailable store'));
  const pageTitle =
    currentPath === '/settings'
      ? 'Settings'
      : createOrder
        ? 'Create order'
        : orderDetails
          ? 'Order details'
          : movementHistory
            ? 'Inventory Movement History'
            : storeRoute && currentPath !== '/stores'
              ? 'Store details'
              : (navigation.find((item) => item.path === currentPath)?.label ??
                'Page not found');

  useEffect(() => {
    document.title = `${pageTitle} | RetailFlow`;
  }, [pageTitle]);

  useEffect(() => {
    if (previousPath.current === pathname) return;
    previousPath.current = pathname;
    const frame = window.requestAnimationFrame(() => {
      const destination = main.current?.querySelector('h1') ?? main.current;
      destination?.focus({ preventScroll: true });
      window.scrollTo(0, 0);
    });
    return () => window.cancelAnimationFrame(frame);
  }, [pathname]);

  useEffect(() => {
    const compact = window.matchMedia('(max-width: 58rem)');
    const closeAtDesktop = () => {
      if (!compact.matches) setDrawerOpen(false);
    };
    compact.addEventListener('change', closeAtDesktop);
    return () => compact.removeEventListener('change', closeAtDesktop);
  }, []);

  return (
    <div className={styles.layout}>
      <a className="skip-link" href="#main-content">
        Skip to main content
      </a>
      <aside className={styles.sidebar} ref={sidebar}>
        <Brand />
        <Navigation scope={scope} liveStoreId={liveStoreId} />
        <div className={styles.sidebarFooter}>
          <WorkspaceHelp live={livePage} />
        </div>
      </aside>
      <div className={styles.workspace}>
        <header className={styles.topbar}>
          <div className={styles.mobileNav}>
            <Dialog
              drawer
              open={drawerOpen}
              onOpenChange={setDrawerOpen}
              title="RetailFlow navigation"
              trigger={
                <Button
                  variant="ghost"
                  size="icon"
                  aria-label="Open navigation"
                >
                  <MenuIcon size={22} aria-hidden="true" />
                </Button>
              }
              onCloseAutoFocus={(event) => {
                if (drawerNavigated.current) event.preventDefault();
                else if (!window.matchMedia('(max-width: 58rem)').matches) {
                  event.preventDefault();
                  sidebar.current
                    ?.querySelector<HTMLElement>('a[aria-current]')
                    ?.focus();
                }
                drawerNavigated.current = false;
              }}
            >
              <Navigation
                scope={scope}
                liveStoreId={liveStoreId}
                onNavigate={(path) => {
                  drawerNavigated.current = currentPath !== path;
                  setDrawerOpen(false);
                }}
              />
              <WorkspaceHelp live={livePage} />
            </Dialog>
            <Brand />
          </div>
          <div className={styles.breadcrumb}>
            <span>Workspace</span>
            <ChevronRight size={15} aria-hidden="true" />
            <strong>{pageTitle}</strong>
          </div>
          {showHeaderStorePicker && (
            <div className={styles.storePicker}>
              <SelectField
                label="Current store"
                hideLabel
                icon={<Store size={16} />}
                value={liveStorePicker ? selectedId : scope}
                disabled={
                  liveStorePicker &&
                  (!directory.data?.length || directory.isError)
                }
                onChange={(event) =>
                  liveStorePicker
                    ? selectStore(event.currentTarget.value)
                    : setScope(event.currentTarget.value)
                }
              >
                <option value="all">{unscopedLabel}</option>
                {liveStorePicker && selectedId !== 'all' && !selectedStore && (
                  <option value={selectedId} disabled>
                    Unavailable store
                  </option>
                )}
                {(liveStorePicker ? (directory.data ?? []) : stores).map(
                  (store) => (
                    <option key={store.id} value={store.id}>
                      {store.name}
                    </option>
                  ),
                )}
              </SelectField>
            </div>
          )}
          <div className={styles.topActions}>
            {!livePage && (
              <span className={styles.sampleLabel}>Sample data</span>
            )}
            {!livePage && (
              <Dialog
                trigger={
                  <Button
                    variant="ghost"
                    size="icon"
                    aria-label="Notifications"
                  >
                    <Bell size={19} aria-hidden="true" />
                  </Button>
                }
                title="Notifications"
                description="Updates for this workspace appear here."
              >
                <Notice tone="neutral">You’re all caught up.</Notice>
              </Dialog>
            )}
            <UserMenu
              scope={scope}
              scoped={
                showHeaderStorePicker &&
                (liveStorePicker ? selectedId !== 'all' : scope !== 'all')
              }
              clearStore={() =>
                liveStorePicker ? selectStore('all') : setScope('all')
              }
              clearStoreLabel={
                liveInventory ? 'Clear store selection' : undefined
              }
            />
          </div>
          {showHeaderStorePicker && (
            <span className="sr-only" role="status">
              Current store: {currentStoreName}
            </span>
          )}
        </header>
        <main
          id="main-content"
          className={styles.content}
          ref={main}
          tabIndex={-1}
        >
          <Outlet />
        </main>
      </div>
    </div>
  );
}
