import { FormError, RetryButton } from '@/shared/ui/requestFeedback';
import { skipToken, useQuery } from '@tanstack/react-query';
import { useEffect, useRef, useState } from 'react';
import type {
  CreateProductRequest,
  ProductDetails,
} from '@/shared/api/contracts';
import { ApiError } from '@/shared/api/errors';
import { sessionApi } from '@/shared/auth/session';
import { Button } from '@/shared/ui/controls';
import { Dialog, DialogClose } from '@/shared/ui/Dialog';
import { Notice } from '@/shared/ui/feedback';
import { ProductForm } from './ProductForm';
import { productChanges, productWriteIssues } from './productValidation';
import type { ProductIssues } from './productValidation';
import styles from './productActions.module.css';

type ProductTarget = { id: string; name: string; sku: string };
type Saved = (
  product: ProductDetails,
  action: 'created' | 'updated' | 'deactivated',
) => void;

export const productDetailKey = (productId?: string) => [
  'product-detail',
  productId,
];

async function readProduct(id: string, signal?: AbortSignal) {
  const { data } = await sessionApi.getAdminProduct(id, { signal });
  return data;
}

export function ProductEditor({
  product,
  onSaved,
  focusCatalog,
}: {
  product?: ProductTarget;
  onSaved: Saved;
  focusCatalog: () => void;
}) {
  const [open, setOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const content = useRef<HTMLDivElement>(null);
  const saved = useRef(false);
  const details = useQuery({
    queryKey: productDetailKey(product?.id),
    queryFn: product
      ? ({ signal }) => readProduct(product.id, signal)
      : skipToken,
    enabled: open && Boolean(product),
  });

  useEffect(() => {
    if (open && details.data && document.activeElement === content.current)
      content.current
        ?.querySelector<HTMLElement>('input:not([readonly])')
        ?.focus();
  }, [open, details.data]);

  async function save(values: CreateProductRequest, original?: ProductDetails) {
    const { data } = original
      ? await sessionApi.updateProduct(
          original.id,
          productChanges(original, values),
        )
      : await sessionApi.createProduct(values);
    saved.current = true;
    setOpen(false);
    onSaved(data, original ? 'updated' : 'created');
  }

  const accessLost =
    details.error instanceof ApiError &&
    (details.error.status === 403 || details.error.status === 404);
  const unavailable = product && (!details.data || accessLost);
  return (
    <Dialog
      open={open}
      onOpenChange={(next) => {
        if (busy) return;
        if (next) saved.current = false;
        setOpen(next);
      }}
      closeDisabled={busy}
      onOpenAutoFocus={(event) => {
        const target =
          content.current?.querySelector<HTMLElement>(
            'input:not([readonly])',
          ) ?? content.current;
        if (target) {
          event.preventDefault();
          target.focus();
        }
      }}
      onCloseAutoFocus={(event) => {
        if (!saved.current) return;
        event.preventDefault();
        focusCatalog();
      }}
      title={product ? 'Edit product' : 'Add product'}
      description={
        product
          ? `Edit the catalog details for ${product.name}.`
          : 'Add a product with a unique SKU. New products are active.'
      }
      trigger={
        product ? (
          <Button aria-label={`Edit ${product.name} (${product.sku})`}>
            Edit
          </Button>
        ) : (
          <Button variant="primary">Add product</Button>
        )
      }
    >
      <div ref={content} tabIndex={-1}>
        {unavailable ? (
          <div>
            {details.isError ? (
              <div role="alert">
                <Notice tone="danger">
                  {productWriteIssues(details.error, 'edit').summary ??
                    'The product could not be loaded.'}
                </Notice>
              </div>
            ) : (
              <p role="status">Loading product details…</p>
            )}
            <div className={styles.actions}>
              <DialogClose>
                <Button>Cancel</Button>
              </DialogClose>
              {details.isError && (
                <RetryButton onRetry={details.refetch}>Retry</RetryButton>
              )}
            </div>
          </div>
        ) : (
          <ProductForm
            product={details.data}
            busy={busy}
            onBusyChange={setBusy}
            onCancel={() => setOpen(false)}
            onSave={save}
            onReadLatest={product && (() => readProduct(product.id))}
          />
        )}
      </div>
    </Dialog>
  );
}

export function ProductDeactivate({
  product,
  onSaved,
  focusCatalog,
}: {
  product: ProductTarget;
  onSaved: Saved;
  focusCatalog: () => void;
}) {
  const [open, setOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const [issues, setIssues] = useState<ProductIssues>();
  const cancel = useRef<HTMLButtonElement>(null);
  const summary = useRef<HTMLDivElement>(null);
  const saved = useRef(false);

  useEffect(() => {
    if (issues && !busy) summary.current?.focus();
  }, [issues, busy]);

  async function deactivate() {
    if (busy) return;
    setBusy(true);
    try {
      const data = issues?.conflict
        ? await readProduct(product.id)
        : (await sessionApi.updateProduct(product.id, { isActive: false }))
            .data;
      if (issues?.conflict && data.isActive) {
        setIssues(undefined);
        return;
      }
      saved.current = true;
      setOpen(false);
      onSaved(data, 'deactivated');
    } catch (error) {
      const issue = productWriteIssues(error, 'deactivate');
      setIssues({ ...issue, conflict: issues?.conflict || issue.conflict });
    } finally {
      setBusy(false);
    }
  }

  return (
    <Dialog
      open={open}
      onOpenChange={(next) => {
        if (busy) return;
        if (next) {
          setIssues(undefined);
          saved.current = false;
        }
        setOpen(next);
      }}
      closeDisabled={busy}
      onOpenAutoFocus={(event) => {
        event.preventDefault();
        cancel.current?.focus();
      }}
      onCloseAutoFocus={(event) => {
        if (!saved.current) return;
        event.preventDefault();
        focusCatalog();
      }}
      title="Deactivate product"
      description={`Deactivating ${product.name} prevents new reservations. Existing reservations continue through the order lifecycle.`}
      trigger={
        <Button aria-label={`Deactivate ${product.name} (${product.sku})`}>
          Deactivate
        </Button>
      }
    >
      {issues && <FormError ref={summary}>{issues.summary}</FormError>}
      <div className={styles.actions}>
        <DialogClose>
          <Button ref={cancel} disabled={busy}>
            Cancel
          </Button>
        </DialogClose>
        <Button
          variant="primary"
          disabled={busy}
          onClick={() => void deactivate()}
        >
          {busy
            ? 'Working…'
            : issues?.conflict
              ? 'Review current status'
              : 'Deactivate product'}
        </Button>
      </div>
    </Dialog>
  );
}
