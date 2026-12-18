import { useMutation, useQueryClient } from '@tanstack/react-query';
import type { ApiResponse, Store } from '@/shared/api/client';
import { invalidateAffectedReads } from '@/shared/api/queryInvalidation';
import { checkAccount } from '@/shared/auth/session';

export const directoryKey = ['stores', 'directory'] as const;
export const storeDetailKey = (id: string) => ['stores', 'detail', id] as const;

export function useStoreWrite<T>(
  save: (values: T) => Promise<ApiResponse<Store>>,
  onSaved: (store: Store) => void,
) {
  const queries = useQueryClient();
  return useMutation({
    mutationFn: save,
    retry: false,
    onSuccess: ({ data }) => {
      const previous = queries.getQueryData<Store>(storeDetailKey(data.id));
      queries.setQueryData(storeDetailKey(data.id), data);
      void invalidateAffectedReads(queries, 'store');
      if (previous && previous.isActive !== data.isActive) {
        void checkAccount({ background: true });
      }
      onSaved(data);
    },
  });
}
