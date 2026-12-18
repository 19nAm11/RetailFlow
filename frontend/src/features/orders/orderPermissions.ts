import type { Account, Store } from '@/shared/api/client';

export function hasOrderWrite(account: Account) {
  return account.memberships.some((membership) =>
    membership.permissions.includes('orderWrite'),
  );
}

export function canWriteOrders(account: Account, store: Store) {
  return (
    store.isActive &&
    account.memberships.some(
      (membership) =>
        membership.storeId === store.id &&
        membership.permissions.includes('orderWrite'),
    )
  );
}
