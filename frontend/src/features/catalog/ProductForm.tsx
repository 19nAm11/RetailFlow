import { FormError } from '@/shared/ui/requestFeedback';
import { useEffect, useId, useRef, useState } from 'react';
import type {
  CreateProductRequest,
  ProductDetails,
} from '@/shared/api/contracts';
import { usdAmount } from '@/shared/format/usd';
import { Button, TextArea, TextInput } from '@/shared/ui/controls';
import { Notice } from '@/shared/ui/feedback';
import {
  productChanges,
  productWriteIssues,
  validateProduct,
} from './productValidation';
import type { ProductField, ProductIssues } from './productValidation';
import styles from './productActions.module.css';

export function ProductForm({
  product,
  busy,
  onBusyChange,
  onCancel,
  onSave,
  onReadLatest,
}: {
  product?: ProductDetails;
  busy: boolean;
  onBusyChange: (busy: boolean) => void;
  onCancel: () => void;
  onSave: (
    values: CreateProductRequest,
    original?: ProductDetails,
  ) => Promise<void>;
  onReadLatest?: () => Promise<ProductDetails>;
}) {
  const [original] = useState(product);
  const [issues, setIssues] = useState<ProductIssues>();
  const [latest, setLatest] = useState<ProductDetails>();
  const [refreshError, setRefreshError] = useState<string>();
  const [operation, setOperation] = useState<'save' | 'read'>();
  const form = useRef<HTMLFormElement>(null);
  const summary = useRef<HTMLDivElement>(null);
  const currentDetails = useRef<HTMLDivElement>(null);
  const focusError = useRef(false);
  const priceHint = useId();
  const editing = Boolean(original);

  function report(next: ProductIssues) {
    focusError.current = true;
    setIssues(next);
  }

  useEffect(() => {
    if (busy || !focusError.current) return;
    const invalid = form.current?.querySelector<HTMLElement>(
      '[aria-invalid="true"]',
    );
    (invalid ?? summary.current)?.focus();
    focusError.current = false;
  }, [busy, issues, refreshError]);

  useEffect(() => {
    if (latest) currentDetails.current?.focus();
  }, [latest]);

  function field(name: ProductField) {
    return {
      name,
      error: issues?.fields[name],
      onChange: () =>
        setIssues((current) => {
          if (!current?.fields[name]) return current;
          const fields = { ...current.fields };
          delete fields[name];
          return { ...current, fields };
        }),
    };
  }

  async function save(data: FormData) {
    const value = (name: ProductField) => String(data.get(name) ?? '');
    const result = validateProduct(
      {
        sku: value('sku'),
        name: value('name'),
        unitPrice: value('unitPrice'),
        description: value('description'),
      },
      editing,
    );
    if ('issues' in result) return report(result.issues);
    if (
      original &&
      Object.keys(productChanges(original, result.values)).length === 0
    ) {
      onCancel();
      return;
    }

    setIssues(undefined);
    setLatest(undefined);
    setRefreshError(undefined);
    setOperation('save');
    onBusyChange(true);
    try {
      await onSave(result.values, original);
    } catch (error) {
      report(productWriteIssues(error, editing ? 'edit' : 'create'));
    } finally {
      onBusyChange(false);
    }
  }

  async function readLatest() {
    if (!onReadLatest) return;
    setRefreshError(undefined);
    setOperation('read');
    onBusyChange(true);
    try {
      setLatest(await onReadLatest());
      setIssues(undefined);
    } catch (error) {
      focusError.current = true;
      setRefreshError(
        productWriteIssues(error, 'edit').summary ??
          'The current product could not be loaded.',
      );
    } finally {
      onBusyChange(false);
    }
  }

  const hasIssues =
    issues?.summary || Object.keys(issues?.fields ?? {}).length > 0;
  return (
    <form
      ref={form}
      className={styles.form}
      noValidate
      aria-busy={busy}
      onSubmit={(event) => {
        event.preventDefault();
        if (!busy && !issues?.conflict)
          void save(new FormData(event.currentTarget));
      }}
    >
      {(hasIssues || refreshError) && (
        <FormError ref={summary}>
          {refreshError ??
            issues?.summary ??
            'Check the highlighted fields and try again.'}
        </FormError>
      )}
      {issues?.conflict && onReadLatest && (
        <div>
          <Button disabled={busy} onClick={() => void readLatest()}>
            {busy && operation === 'read'
              ? 'Loading…'
              : 'Review current product'}
          </Button>
        </div>
      )}
      {latest && (
        <div ref={currentDetails} role="status" tabIndex={-1}>
          <Notice tone="info">
            <p>Current product data. Your draft is still in the form below.</p>
            <dl>
              <dt>Name</dt>
              <dd>{latest.name}</dd>
              <dt>Unit price</dt>
              <dd>{usdAmount(BigInt(latest.unitPrice.replace('.', '')))}</dd>
              <dt>Description</dt>
              <dd>{latest.description ?? 'None'}</dd>
            </dl>
          </Notice>
        </div>
      )}
      <fieldset className={styles.fields} disabled={busy}>
        <TextInput
          label="SKU"
          required={!editing}
          readOnly={editing}
          defaultValue={original?.sku}
          autoCapitalize="characters"
          spellCheck={false}
          {...field('sku')}
        />
        <TextInput
          label="Product name"
          required
          defaultValue={original?.name}
          {...field('name')}
        />
        <div>
          <TextInput
            label="Unit price (USD)"
            required
            inputMode="decimal"
            placeholder="0.00"
            defaultValue={original?.unitPrice}
            aria-describedby={priceHint}
            {...field('unitPrice')}
          />
          <p className={styles.hint} id={priceHint}>
            Use a period and up to two decimal places.
          </p>
        </div>
        <TextArea
          label="Description (optional)"
          rows={3}
          defaultValue={original?.description ?? ''}
          {...field('description')}
        />
      </fieldset>
      <div className={styles.actions}>
        <Button disabled={busy} onClick={onCancel}>
          Cancel
        </Button>
        <Button
          variant="primary"
          type="submit"
          disabled={busy || Boolean(issues?.conflict)}
        >
          {busy && operation === 'save'
            ? 'Saving…'
            : editing
              ? 'Save changes'
              : 'Create product'}
        </Button>
      </div>
    </form>
  );
}
