import type { OrderStatus } from '@/shared/api/contracts';
import { Badge } from '@/shared/ui/feedback';

export const orderStatusLabels = {
  reserved: 'Reserved',
  confirmed: 'Confirmed',
  cancelled: 'Cancelled',
  expired: 'Expired',
} satisfies Record<OrderStatus, string>;

const statusTone = {
  reserved: 'warning',
  confirmed: 'success',
  cancelled: 'danger',
  expired: 'neutral',
} as const;

export function OrderStatusBadge({ status }: { status: OrderStatus }) {
  return <Badge tone={statusTone[status]}>{orderStatusLabels[status]}</Badge>;
}
