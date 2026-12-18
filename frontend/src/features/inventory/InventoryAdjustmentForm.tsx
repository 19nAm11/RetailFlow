import { FormError } from '@/shared/ui/requestFeedback';
import { ApiError } from '@/shared/api/errors';
import { useEffect, useId, useRef, useState } from 'react';
import type { InventoryAdjustmentRequest } from '@/shared/api/contracts';
import { Button, SelectField, TextArea, TextInput } from '@/shared/ui/controls';
import { Notice } from '@/shared/ui/feedback';
import { DataTable } from '@/shared/ui/DataTable';
import {
  adjustmentIssues,
  maxStock,
  projectedQuantities,
  quantityDelta,
  validateAdjustment,
} from './adjustmentValidation';
import type {
  AdjustmentDraft,
  AdjustmentIssues,
  AdjustmentTarget,
  Quantities,
} from './adjustmentValidation';
import styles from './InventoryAdjustment.module.css';
import { RecentAdjustmentMovements } from './RecentAdjustmentMovements';

const units = new Intl.NumberFormat('en-US');
const metrics = [
  ['onHand', 'On hand (physical)'],
  ['reserved', 'Reserved'],
  ['available', 'Available'],
] as const;

function StockPreview({
  current,
  delta,
}: {
  current: Quantities;
  delta?: number;
}) {
  const projected =
    delta === undefined ? undefined : projectedQuantities(current, delta);
  return (
    <section className={styles.preview} aria-label="Stock projection">
      <h3>Stock projection</h3>
      <p className={styles.hint}>
        The projection uses the last loaded balance. The server checks the
        current balance when you save.
      </p>
      <DataTable caption="Current and projected stock">
        <thead>
          <tr>
            <th scope="col">Quantity</th>
            <th scope="col">Current</th>
            <th scope="col">Projected</th>
          </tr>
        </thead>
        <tbody>
          {metrics.map(([key, label]) => (
            <tr key={key}>
              <th scope="row">{label}</th>
              <td>{units.format(current[key])}</td>
              <td>{projected ? units.format(projected[key]) : '—'}</td>
            </tr>
          ))}
        </tbody>
      </DataTable>
      {projected &&
        (projected.available < 0 || projected.onHand > maxStock) && (
          <Notice tone="warning">
            {projected.available < 0
              ? 'This would reduce physical stock below the number of reserved units in the current preview.'
              : 'This would exceed the maximum on-hand quantity in the current preview.'}
          </Notice>
        )}
    </section>
  );
}

type DraftField = keyof AdjustmentDraft;
export function InventoryAdjustmentForm({
  target,
  current,
  busy,
  onBusyChange,
  onSubmit,
  onRefresh,
  onBack,
}: {
  target: AdjustmentTarget;
  current: Quantities;
  busy: boolean;
  onBusyChange: (busy: boolean) => void;
  onSubmit: (request: InventoryAdjustmentRequest) => Promise<void>;
  onRefresh: () => Promise<void>;
  onBack: () => void;
}) {
  const [draft, setDraft] = useState<AdjustmentDraft>({
    kind: '',
    quantity: '',
    reason: '',
  });
  const [issues, setIssues] = useState<AdjustmentIssues>();
  const [readError, setReadError] = useState<string>();
  const [refreshed, setRefreshed] = useState(false);
  const [showMovements, setShowMovements] = useState(false);
  const [operation, setOperation] = useState<'save' | 'refresh'>();
  const kindField = useRef<HTMLSelectElement>(null);
  const quantityField = useRef<HTMLInputElement>(null);
  const form = useRef<HTMLFormElement>(null);
  const inFlight = useRef(false);
  const summary = useRef<HTMLDivElement>(null);
  const focus = useRef<'error' | 'quantity' | undefined>(undefined);
  const quantityHint = useId();
  const reasonHint = useId();

  useEffect(() => {
    kindField.current?.focus();
  }, []);

  useEffect(() => {
    if (busy || !focus.current) return;
    if (focus.current === 'quantity') quantityField.current?.focus();
    else {
      const invalid = form.current?.querySelector<HTMLElement>(
        '[aria-invalid="true"]',
      );
      (invalid ?? summary.current)?.focus();
    }
    focus.current = undefined;
  }, [busy, issues, readError]);

  function edit(field: DraftField, value: string) {
    setDraft((currentDraft) =>
      field === 'kind' && currentDraft.kind !== value
        ? { ...currentDraft, kind: value, reason: '' }
        : { ...currentDraft, [field]: value },
    );
    setIssues((previous) => {
      if (!previous || previous.recovery) return previous;
      const fields = { ...previous.fields };
      delete fields[field];
      if (field === 'kind') {
        delete fields.reason;
        delete fields.quantity;
      }
      return { ...previous, fields };
    });
  }

  async function save() {
    if (inFlight.current || issues?.recovery) return;
    const result = validateAdjustment(target, draft);
    if ('issues' in result) {
      focus.current = 'error';
      setIssues(result.issues);
      return;
    }

    inFlight.current = true;
    onBusyChange(true);
    setOperation('save');
    setIssues(undefined);
    setRefreshed(false);
    try {
      await onSubmit(result.request);
    } catch (error) {
      focus.current = 'error';
      setIssues(adjustmentIssues(error));
    } finally {
      inFlight.current = false;
      onBusyChange(false);
    }
  }

  async function refresh() {
    if (inFlight.current) return;
    inFlight.current = true;
    onBusyChange(true);
    setOperation('refresh');
    setReadError(undefined);
    try {
      await onRefresh();
      focus.current = 'quantity';
      setIssues(undefined);
      setRefreshed(true);
    } catch (error) {
      focus.current = 'error';
      setReadError(
        error instanceof ApiError
          ? error.message
          : 'The balance could not be loaded.',
      );
    } finally {
      inFlight.current = false;
      onBusyChange(false);
    }
  }

  const correction = draft.kind === 'correction';
  const hasIssues =
    issues?.summary || Object.values(issues?.fields ?? {}).some(Boolean);
  return (
    <form
      ref={form}
      className={styles.form}
      noValidate
      aria-busy={busy}
      onSubmit={(event) => {
        event.preventDefault();
        void save();
      }}
    >
      {(hasIssues || readError) && (
        <FormError ref={summary}>
          {issues?.summary ?? 'Check the highlighted fields and try again.'}
          {readError && <p>Could not refresh the balance. {readError}</p>}
        </FormError>
      )}
      {issues?.recovery === 'refresh' && (
        <div>
          <Button disabled={busy} onClick={() => void refresh()}>
            {busy && operation === 'refresh'
              ? 'Refreshing…'
              : 'Refresh balance'}
          </Button>
        </div>
      )}
      {issues?.recovery === 'reconcile' && (
        <div className={styles.stage}>
          {!showMovements && (
            <Button onClick={() => setShowMovements(true)}>
              Review recent movements
            </Button>
          )}
          {showMovements && <RecentAdjustmentMovements {...target} />}
        </div>
      )}
      {refreshed && (
        <div role="status">
          <Notice>
            Balance refreshed. Review the new projection before saving.
          </Notice>
        </div>
      )}
      <fieldset disabled={busy} className={styles.fields}>
        <SelectField
          ref={kindField}
          label="Adjustment type"
          name="kind"
          required
          value={draft.kind}
          error={issues?.fields.kind}
          onChange={(event) => edit('kind', event.currentTarget.value)}
        >
          <option value="">Select an adjustment type</option>
          <option value="receipt">Receive stock</option>
          <option value="correction">Manual correction</option>
        </SelectField>
        <div>
          <TextInput
            ref={quantityField}
            label="Quantity"
            name="quantityDelta"
            required
            spellCheck={false}
            inputMode={correction ? 'text' : 'numeric'}
            value={draft.quantity}
            aria-describedby={quantityHint}
            error={issues?.fields.quantity}
            onChange={(event) => edit('quantity', event.currentTarget.value)}
          />
          <p className={styles.hint} id={quantityHint}>
            {correction
              ? 'Enter a positive number to add units or a negative number to remove units.'
              : 'Enter the whole number of units received.'}
          </p>
        </div>
        {correction ? (
          <div>
            <TextInput
              label="Reason code"
              name="reasonCode"
              required
              value={draft.reason}
              spellCheck={false}
              autoCapitalize="characters"
              aria-describedby={reasonHint}
              error={issues?.fields.reason}
              onChange={(event) => edit('reason', event.currentTarget.value)}
            />
            <p className={styles.hint} id={reasonHint}>
              For example, CYCLE_COUNT or DAMAGED_STOCK.
            </p>
          </div>
        ) : (
          <TextArea
            label="Reason"
            name="reason"
            rows={2}
            required
            value={draft.reason}
            error={issues?.fields.reason}
            onChange={(event) => edit('reason', event.currentTarget.value)}
          />
        )}
      </fieldset>
      <StockPreview
        current={current}
        delta={quantityDelta(draft.kind, draft.quantity)}
      />
      <div className={styles.actions}>
        <Button
          disabled={busy || issues?.recovery === 'reconcile'}
          onClick={onBack}
        >
          Change product
        </Button>
        <Button
          variant="primary"
          type="submit"
          disabled={busy || Boolean(issues?.recovery)}
        >
          {busy && operation === 'save' ? 'Saving…' : 'Save adjustment'}
        </Button>
      </div>
    </form>
  );
}
