import { RetryButton } from '@/shared/ui/requestFeedback';
import { useQuery } from '@tanstack/react-query';
import { useRef, useState } from 'react';
import type {
  InventoryAdjustmentRequest,
  InventoryMovement,
} from '@/shared/api/contracts';
import { sessionApi } from '@/shared/auth/session';
import { Button } from '@/shared/ui/controls';
import { Dialog } from '@/shared/ui/Dialog';
import { Notice } from '@/shared/ui/feedback';
import { InventoryProductPicker } from './InventoryProductPicker';
import type { InventoryProduct } from './InventoryProductPicker';
import styles from './InventoryAdjustment.module.css';
import { InventoryAdjustmentForm } from './InventoryAdjustmentForm';

function ProductAdjustment({
  storeId,
  product,
  busy,
  setBusy,
  onSave,
  onBack,
}: {
  storeId: string;
  product: InventoryProduct;
  busy: boolean;
  setBusy: (busy: boolean) => void;
  onSave: (request: InventoryAdjustmentRequest) => Promise<void>;
  onBack: () => void;
}) {
  const balance = useQuery({
    queryKey: ['inventory', 'adjustment-balance', storeId, product.id],
    queryFn: ({ signal }) =>
      sessionApi
        .getInventory(storeId, product.id, { signal })
        .then(({ data }) => data),
    gcTime: 0,
  });

  return (
    <div className={styles.stage}>
      <p>
        <strong>{product.name}</strong> · {product.sku}
      </p>
      {balance.data?.updatedAt === null && (
        <Notice tone="neutral">
          This product has no recorded balance here. A positive adjustment
          creates one.
        </Notice>
      )}
      {!balance.data ? (
        <>
          {balance.isError ? (
            <div role="alert">
              <Notice tone="danger">{balance.error.message}</Notice>
            </div>
          ) : (
            <p role="status">Loading current stock…</p>
          )}
          <div className={styles.actions}>
            <Button onClick={onBack}>Change product</Button>
            {balance.isError && (
              <RetryButton onRetry={balance.refetch}>
                Retry balance lookup
              </RetryButton>
            )}
          </div>
        </>
      ) : (
        <InventoryAdjustmentForm
          target={{ storeId, productId: product.id }}
          current={balance.data}
          busy={busy}
          onBusyChange={setBusy}
          onSubmit={onSave}
          onRefresh={async () => {
            await balance.refetch({ throwOnError: true });
          }}
          onBack={onBack}
        />
      )}
    </div>
  );
}

export function InventoryAdjustment({
  storeId,
  storeName,
  onSaved,
  focusInventory,
}: {
  storeId: string;
  storeName: string;
  onSaved: (movement: InventoryMovement) => void;
  focusInventory: () => void;
}) {
  const [open, setOpen] = useState(false);
  const [product, setProduct] = useState<InventoryProduct>();
  const [busy, setBusy] = useState(false);
  const content = useRef<HTMLDivElement>(null);
  const saved = useRef(false);

  return (
    <Dialog
      open={open}
      onOpenChange={(next) => {
        if (busy) return;
        if (next) {
          saved.current = false;
          setProduct(undefined);
        }
        setOpen(next);
      }}
      closeDisabled={busy}
      onOpenAutoFocus={(event) => {
        const search = content.current?.querySelector<HTMLInputElement>(
          'input[type="search"]',
        );
        if (search) {
          event.preventDefault();
          search.focus();
        }
      }}
      onCloseAutoFocus={(event) => {
        if (!saved.current) return;
        event.preventDefault();
        focusInventory();
      }}
      title="Adjust stock"
      description={`Receive stock or record a manual correction at ${storeName}.`}
      trigger={<Button variant="primary">Adjust stock</Button>}
    >
      <div ref={content}>
        {product ? (
          <ProductAdjustment
            storeId={storeId}
            product={product}
            busy={busy}
            setBusy={setBusy}
            onBack={() => setProduct(undefined)}
            onSave={async (request) => {
              const { data } = await sessionApi.adjustInventory(request);
              saved.current = true;
              setOpen(false);
              onSaved(data);
            }}
          />
        ) : (
          <InventoryProductPicker storeId={storeId} onSelect={setProduct} />
        )}
      </div>
    </Dialog>
  );
}
