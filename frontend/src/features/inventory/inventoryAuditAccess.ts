import type { Account, Store } from '@/shared/api/client';

export function hasInventoryAuditAccess(account: Account) {
  return (
    account.globalStorePermissions.includes('inventoryAuditRead') ||
    account.memberships.some((membership) =>
      membership.permissions.includes('inventoryAuditRead'),
    )
  );
}

export function canAuditInventory(account: Account, store: Store) {
  return (
    account.globalStorePermissions.includes('inventoryAuditRead') ||
    (store.isActive &&
      account.memberships.some(
        (membership) =>
          membership.storeId === store.id &&
          membership.permissions.includes('inventoryAuditRead'),
      ))
  );
}
