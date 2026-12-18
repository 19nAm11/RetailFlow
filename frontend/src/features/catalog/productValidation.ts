import type {
  CreateProductRequest,
  ProductDetails,
  UpdateProductRequest,
} from '@/shared/api/contracts';
import { ApiError } from '@/shared/api/errors';

export const productFields = [
  'sku',
  'name',
  'unitPrice',
  'description',
] as const;
export type ProductField = (typeof productFields)[number];
export type ProductDraft = Record<ProductField, string>;
export type ProductIssues = {
  fields: Partial<Record<ProductField, string>>;
  summary?: string;
  conflict?: boolean;
};

const trim = (value: string) =>
  value.replace(/^\p{White_Space}+|\p{White_Space}+$/gu, '');

function normalizePrice(value: string) {
  if (!/^(?:\d+(?:\.\d{1,2})?|\.\d{1,2})$/.test(value)) return undefined;
  const [whole = '', cents = ''] = value.split('.');
  const dollars = whole.replace(/^0+/, '') || '0';
  if (dollars.length > 10) return undefined;
  return `${dollars}.${cents.padEnd(2, '0')}`;
}

export function validateProduct(
  draft: ProductDraft,
  editing: boolean,
): { values: CreateProductRequest } | { issues: ProductIssues } {
  const sku = trim(draft.sku);
  const name = trim(draft.name);
  const description = trim(draft.description);
  const price = trim(draft.unitPrice);
  const unitPrice = normalizePrice(price);
  const fields: ProductIssues['fields'] = {};
  if (!editing && (!sku || sku.length > 64 || /\p{Cc}/u.test(sku)))
    fields.sku = 'Enter 1 to 64 characters without control characters.';
  if (!name || name.length > 200 || /\p{Cc}/u.test(name))
    fields.name = 'Enter 1 to 200 characters without control characters.';
  if (description.length > 1000 || description.includes('\0'))
    fields.description =
      'Use at most 1,000 characters and remove any NUL characters.';
  if (!unitPrice) {
    fields.unitPrice = price
      ? 'Enter a USD amount from 0.00 to 9,999,999,999.99 with up to two decimal places.'
      : 'Enter a unit price.';
    return { issues: { fields } };
  }
  return Object.keys(fields).length
    ? { issues: { fields } }
    : { values: { sku, name, description: description || null, unitPrice } };
}

export function productChanges(
  product: ProductDetails,
  values: CreateProductRequest,
): UpdateProductRequest {
  const changes: UpdateProductRequest = {};
  if (values.name !== product.name) changes.name = values.name;
  if (values.unitPrice !== product.unitPrice)
    changes.unitPrice = values.unitPrice;
  const description = values.description ?? null;
  if (description !== product.description) changes.description = description;
  return changes;
}

export function productWriteIssues(
  error: unknown,
  mode: 'create' | 'edit' | 'deactivate',
): ProductIssues {
  if (!(error instanceof ApiError))
    return {
      fields: {},
      summary: 'The product request could not be completed.',
    };
  if (error.status === 403)
    return {
      fields: {},
      summary: 'You don’t have permission to change this product catalog.',
    };
  if (error.status === 404)
    return { fields: {}, summary: 'This product is no longer available.' };
  if (error.code === 'product-sku-conflict' && mode === 'create')
    return { fields: { sku: error.message } };
  if (error.code === 'product-update-conflict')
    return { fields: {}, summary: error.message, conflict: true };
  const fields: ProductIssues['fields'] = {};
  const other: string[] = [];
  for (const [key, messages] of Object.entries(error.errors ?? {})) {
    const field = productFields.find(
      (candidate) =>
        candidate.toLowerCase() === key.replace(/^\$\./, '').toLowerCase(),
    );
    if (
      field &&
      mode !== 'deactivate' &&
      !(mode === 'edit' && field === 'sku') &&
      messages.length
    )
      fields[field] = messages.join(' ');
    else other.push(...messages);
  }
  return {
    fields,
    summary:
      other.join(' ') ||
      (Object.keys(fields).length ? undefined : error.message),
  };
}
