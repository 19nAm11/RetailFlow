import { useQuery } from '@tanstack/react-query';
import { useSearchParams } from 'react-router';
import { sessionApi } from '@/shared/auth/session';
import type { Store } from '@/shared/api/client';

export const accessibleStoresKey = ['stores', 'accessible'] as const;

async function loadStores(signal: AbortSignal) {
  const stores = new Map<string, Store>();
  let cursor: string | undefined;
  do {
    const { data } = await sessionApi.listStores(
      { limit: 100, cursor },
      { signal },
    );
    for (const store of data.items) stores.set(store.id, store);
    cursor = data.nextCursor ?? undefined;
  } while (cursor);
  return [...stores.values()];
}

export function useAccessibleStores(enabled: boolean) {
  const [params, setParams] = useSearchParams();
  const directory = useQuery({
    queryKey: accessibleStoresKey,
    queryFn: ({ signal }) => loadStores(signal),
    enabled,
    staleTime: 30_000,
  });
  const selectedId = params.get('store')?.toLowerCase() || 'all';
  const selectedStore = directory.data?.find(
    (store) => store.id === selectedId,
  );

  function selectStore(id: string) {
    const next = new URLSearchParams(params);
    if (id === 'all') next.delete('store');
    else next.set('store', id);
    setParams(next, { preventScrollReset: true });
  }
  return { directory, selectedId, selectedStore, selectStore };
}
