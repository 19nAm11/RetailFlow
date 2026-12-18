import { useQuery } from '@tanstack/react-query';
import { sessionApi } from '@/shared/auth/session';
import { usdAmount } from '@/shared/format/usd';
import { Button, TextInput } from '@/shared/ui/controls';
import { DataTable } from '@/shared/ui/DataTable';
import { RetryButton } from '@/shared/ui/requestFeedback';
import type { OrderLine } from './orderIntent';
import { readQuantity } from './orderIntent';
import styles from './CreateOrderPage.module.css';

const units = new Intl.NumberFormat('en-US');

function StockAvailability({
  storeId,
  line,
}: {
  storeId: string;
  line: OrderLine;
}) {
  const stock = useQuery({
    queryKey: ['inventory', 'order-stock', storeId, line.id],
    queryFn: ({ signal }) =>
      sessionApi
        .getInventory(storeId, line.id, { signal })
        .then(({ data }) => data),
    enabled: Boolean(storeId),
  });
  if (!storeId) return <span className={styles.lookup}>Select a store</span>;
  if (stock.isPending)
    return <span className={styles.lookup}>Checking stock…</span>;
  if (stock.isError)
    return (
      <>
        <span className={styles.lookup}>Stock unavailable</span>{' '}
        <RetryButton
          label={`Retry stock check for ${line.sku}`}
          onRetry={stock.refetch}
        >
          Retry
        </RetryButton>
      </>
    );
  const requested = readQuantity(line.quantity);
  const short = requested !== undefined && requested > stock.data.available;
  return (
    <>
      {units.format(stock.data.available)} available
      {short && (
        <p className={styles.lookup}>
          Requested quantity exceeds this stock check.
        </p>
      )}
    </>
  );
}

export function OrderCart({
  lines,
  storeId,
  locked,
  errors,
  onQuantity,
  onRemove,
}: {
  lines: OrderLine[];
  storeId: string;
  locked: boolean;
  errors: Record<string, string>;
  onQuantity: (id: string, quantity: string) => void;
  onRemove: (id: string) => void;
}) {
  return (
    <DataTable caption="Order items">
      <thead>
        <tr>
          <th scope="col">Product</th>
          <th scope="col" data-align="end">
            Unit price (USD)
          </th>
          <th scope="col">Stock check</th>
          <th scope="col">Quantity</th>
          <th scope="col">Actions</th>
        </tr>
      </thead>
      <tbody>
        {lines.map((line) => (
          <tr key={line.id}>
            <th scope="row" className={styles.product}>
              {line.name}
              <small>{line.sku}</small>
            </th>
            <td data-align="end">
              {usdAmount(BigInt(line.unitPrice.replace('.', '')))}
            </td>
            <td>
              <StockAvailability storeId={storeId} line={line} />
            </td>
            <td>
              <TextInput
                className={styles.quantity}
                label={`Quantity for ${line.sku}`}
                hideLabel
                required
                inputMode="numeric"
                value={line.quantity}
                error={errors[line.id]}
                readOnly={locked}
                onChange={(event) =>
                  onQuantity(line.id, event.currentTarget.value)
                }
              />
            </td>
            <td>
              <Button
                variant="ghost"
                disabled={locked}
                aria-label={`Remove ${line.sku}`}
                onClick={() => onRemove(line.id)}
              >
                Remove
              </Button>
            </td>
          </tr>
        ))}
      </tbody>
    </DataTable>
  );
}
