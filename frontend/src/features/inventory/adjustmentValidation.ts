import type { InventoryAdjustmentRequest } from '@/shared/api/contracts';
import { ApiError } from '@/shared/api/errors';

export const maxStock = 2_147_483_647;
export type AdjustmentDraft = {
  kind: string;
  quantity: string;
  reason: string;
};
type AdjustmentField = keyof AdjustmentDraft;
export type AdjustmentIssues = {
  fields: Partial<Record<AdjustmentField, string>>;
  summary?: string;
  recovery?: 'refresh' | 'reconcile' | 'close';
};

export type AdjustmentTarget = { storeId: string; productId: string };
export type Quantities = {
  onHand: number;
  reserved: number;
  available: number;
};
const trim = (value: string) =>
  value.replace(/^\p{White_Space}+|\p{White_Space}+$/gu, '');

export function quantityDelta(kind: string, input: string) {
  if (kind !== 'receipt' && kind !== 'correction') return undefined;
  const value = trim(input);
  if (!/^[+-]?[0-9]+$/.test(value)) return undefined;
  const parsed = Number(value);
  const minimum = kind === 'receipt' ? 1 : -2_147_483_648;
  if (
    !Number.isInteger(parsed) ||
    parsed === 0 ||
    parsed < minimum ||
    parsed > maxStock
  )
    return undefined;
  return parsed;
}

export function projectedQuantities(
  current: Quantities,
  delta: number,
): Quantities {
  const onHand = current.onHand + delta;
  return {
    onHand,
    reserved: current.reserved,
    available: onHand - current.reserved,
  };
}

export function validateAdjustment(
  target: AdjustmentTarget,
  draft: AdjustmentDraft,
): { request: InventoryAdjustmentRequest } | { issues: AdjustmentIssues } {
  const { kind } = draft;
  const fields: AdjustmentIssues['fields'] = {};
  const delta = quantityDelta(kind, draft.quantity);
  if (kind !== 'receipt' && kind !== 'correction')
    fields.kind = 'Choose an adjustment type.';
  if (!trim(draft.quantity)) fields.quantity = 'Enter a quantity.';
  else if (!fields.kind && delta === undefined)
    fields.quantity =
      kind === 'receipt'
        ? 'Enter a whole number from 1 to 2,147,483,647.'
        : 'Enter a nonzero whole number from -2,147,483,648 to 2,147,483,647.';

  const reason = kind === 'correction' ? draft.reason : trim(draft.reason);
  if (!reason)
    fields.reason =
      kind === 'correction' ? 'Enter a reason code.' : 'Enter a reason.';
  else if (kind === 'correction' && !/^[A-Z][A-Z0-9_]{0,63}$/.test(reason))
    fields.reason =
      'Use 1 to 64 uppercase letters, digits, or underscores, starting with a letter.';
  else if (
    kind === 'receipt' &&
    (reason.length > 500 || /\p{Cc}/u.test(reason))
  )
    fields.reason =
      'Enter a reason of 1 to 500 characters without control characters.';

  if (Object.keys(fields).length || delta === undefined)
    return { issues: { fields } };
  return {
    request:
      kind === 'receipt'
        ? { ...target, kind, quantityDelta: delta, reason }
        : {
            ...target,
            kind: 'correction',
            quantityDelta: delta,
            reasonCode: reason,
          },
  };
}

export function adjustmentIssues(error: unknown): AdjustmentIssues {
  if (
    !(error instanceof ApiError) ||
    error.kind === 'network' ||
    error.kind === 'invalid-response' ||
    error.status === 408 ||
    (error.status ?? 0) >= 500
  ) {
    return {
      fields: {},
      recovery: 'reconcile',
      summary:
        'RetailFlow could not confirm whether this adjustment was saved. Review recent movements before submitting another adjustment.',
    };
  }
  if (error.status === 409)
    return { fields: {}, recovery: 'refresh', summary: error.message };
  if (error.status === 403 || error.status === 404) {
    return {
      fields: {},
      recovery: 'close',
      summary:
        error.status === 403
          ? 'You no longer have permission to adjust stock at this store.'
          : 'The selected product could not be found.',
    };
  }
  const fields: AdjustmentIssues['fields'] = {};
  const other: string[] = [];
  for (const [key, messages] of Object.entries(error.errors ?? {})) {
    switch (key.replace(/^\$\./, '').toLowerCase()) {
      case 'quantitydelta':
        fields.quantity = messages.join(' ');
        break;
      case 'kind':
        fields.kind = messages.join(' ');
        break;
      case 'reason':
      case 'reasoncode':
        fields.reason = messages.join(' ');
        break;
      default:
        other.push(...messages);
    }
  }
  return {
    fields,
    summary:
      other.join(' ') ||
      (Object.keys(fields).length ? undefined : error.message),
  };
}
