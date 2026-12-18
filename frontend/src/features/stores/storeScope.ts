import { useSearchParams } from 'react-router';

export const stores = [
  {
    id: 'brooklyn-central',
    name: 'Brooklyn Central',
    city: 'Brooklyn, NY',
    code: 'NY-101',
  },
  {
    id: 'manhattan-west',
    name: 'Manhattan West',
    city: 'Manhattan, NY',
    code: 'NY-104',
  },
  {
    id: 'queens-north',
    name: 'Queens North',
    city: 'Queens, NY',
    code: 'NY-108',
  },
  {
    id: 'jersey-city',
    name: 'Jersey City',
    city: 'Jersey City, NJ',
    code: 'NJ-201',
  },
] as const;

export type StoreScope = 'all' | (typeof stores)[number]['id'];

export function storeName(scope: StoreScope) {
  return stores.find((store) => store.id === scope)?.name ?? 'All stores';
}

export function scopedPath(pathname: string, scope: string) {
  return scope === 'all'
    ? pathname
    : `${pathname}?store=${encodeURIComponent(scope)}`;
}

export function useStoreScope(): {
  scope: StoreScope;
  setScope: (value: string) => void;
} {
  const [params, setParams] = useSearchParams();
  const scope =
    stores.find((store) => store.id === params.get('store'))?.id ?? 'all';

  function setScope(value: string) {
    if (value !== 'all' && !stores.some((store) => store.id === value)) return;
    const next = new URLSearchParams(params);
    if (value === 'all') next.delete('store');
    else next.set('store', value);
    setParams(next, { preventScrollReset: true });
  }

  return { scope, setScope };
}
