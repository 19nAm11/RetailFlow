import { storeName, useStoreScope } from '@/features/stores/storeScope';
import { OrdersListPage } from '@/features/orders/OrdersListPage';
import { useSession } from '@/shared/auth/session';
import { PageHeading } from '@/shared/ui/PageHeading';
import { OrdersPanel } from './OrdersPanel';

export function OrdersPage() {
  const { scope } = useStoreScope();
  const session = useSession();
  if (session.kind === 'authenticated')
    return <OrdersListPage account={session.account} />;
  return (
    <>
      <PageHeading
        title="Orders"
        description={`Review recent orders for ${storeName(scope)}.`}
      />
      <OrdersPanel />
    </>
  );
}
