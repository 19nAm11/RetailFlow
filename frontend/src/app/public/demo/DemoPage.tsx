import { useMemo } from 'react';
import { NavLink, useLocation, useSearchParams } from 'react-router';
import {
  BarChart3,
  Boxes,
  ClipboardList,
  FlaskConical,
  LayoutDashboard,
  Package,
  Store,
} from 'lucide-react';
import { demoPaths } from '@/shared/auth/paths';
import { SelectField } from '@/shared/ui/controls';
import { PrimaryCTA, PublicPageContainer } from '../PublicLayout';
import { demo } from './queries';
import { Dashboard, Analytics } from './Reports';
import { Inventory, Orders, Products, Stores } from './Lists';
import styles from './demo.module.css';

const screens = {
  '/demo': [LayoutDashboard, 'Dashboard', 'Retail overview', Dashboard],
  '/demo/stores': [Store, 'Stores', 'Stores', Stores],
  '/demo/products': [Package, 'Products', 'Products', Products],
  '/demo/inventory': [Boxes, 'Inventory', 'Inventory', Inventory],
  '/demo/orders': [ClipboardList, 'Orders', 'Orders', Orders],
  '/demo/analytics': [BarChart3, 'Analytics', 'Sales analytics', Analytics],
} as const;

export function DemoPage() {
  const { pathname } = useLocation();
  const [params, setParams] = useSearchParams();
  const storeId = params.get('store');
  const scope = useMemo(() => demo.scope(storeId), [storeId]);
  const path = demoPaths.find((p) => p === pathname.replace(/\/+$/, ''))!;
  const [, , title, Screen] = screens[path];
  const global = path === '/demo/stores' || path === '/demo/products';
  const search = scope.store ? '?store=' + scope.store.id : '';
  return (
    <PublicPageContainer>
      <div className={styles.demo}>
        <div className={styles.header}>
          <div className={styles.wrap}>
            <div className={styles.banner}>
              <span>
                <FlaskConical size={16} aria-hidden="true" />
                Demo Environment
              </span>
              <p>Read-only · Fictional data</p>
              <PrimaryCTA to="/register">Sign Up</PrimaryCTA>
            </div>
            <nav aria-label="Demo pages" className={styles.nav}>
              {demoPaths.map((to) => {
                const [Icon, label] = screens[to];
                return (
                  <NavLink key={to} to={to + search} end>
                    <Icon size={17} aria-hidden="true" />
                    {label}
                  </NavLink>
                );
              })}
            </nav>
          </div>
        </div>
        <div className={styles.wrap}>
          <div className={styles.heading}>
            <div>
              <h1 tabIndex={-1}>{title}</h1>
              <p>
                {global
                  ? 'All locations · June 14, 2026'
                  : path === '/demo/inventory'
                    ? 'Inventory snapshot · June 14, 2026 at 18:00 UTC'
                    : 'June 1–14, 2026 · Through 18:00 UTC'}
              </p>
            </div>
            {!global && (
              <SelectField
                label="Store"
                hideLabel
                icon={<Store size={17} />}
                value={scope.store?.id ?? ''}
                onChange={(event) =>
                  setParams(
                    event.target.value ? { store: event.target.value } : {},
                    { replace: true },
                  )
                }
              >
                <option value="">All stores</option>
                {demo.stores.map((store) => (
                  <option key={store.id} value={store.id}>
                    {store.name}
                  </option>
                ))}
              </SelectField>
            )}
          </div>
          <p className="sr-only" role="status">
            {title} for{' '}
            {global ? 'all locations' : (scope.store?.name ?? 'all stores')}
          </p>
          <Screen key={path} scope={scope} />
        </div>
      </div>
    </PublicPageContainer>
  );
}
