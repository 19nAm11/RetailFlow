import { ApiError } from '@/shared/api/client';
import type {
  CreateStoreRequest,
  Store,
  UpdateStoreRequest,
} from '@/shared/api/client';

const fields = ['code', 'name', 'city', 'region', 'countryCode'] as const;
export type StoreField = (typeof fields)[number];
export type StoreDraft = Record<StoreField, string>;
export type StoreIssues = {
  fields: Partial<Record<StoreField, string>>;
  summary?: string;
};

const requiredText = (value: string, limit: number) =>
  value.length > 0 && value.length <= limit && !/\p{Cc}/u.test(value);

export function validateStore(
  draft: StoreDraft,
  editing: boolean,
): { values: CreateStoreRequest } | { issues: StoreIssues } {
  // Match .NET's Unicode whitespace trimming and UTF-16 length limits.
  const trim = (value: string) =>
    value.replace(/^\p{White_Space}+|\p{White_Space}+$/gu, '');
  const code = trim(draft.code);
  const name = trim(draft.name);
  const city = trim(draft.city);
  const region = trim(draft.region);
  const country = trim(draft.countryCode);
  const errors: StoreIssues['fields'] = {};
  if (
    !editing &&
    (code.length > 64 || !/^[A-Za-z0-9][A-Za-z0-9_-]*$/.test(code))
  )
    errors.code =
      'Use 1 to 64 ASCII characters. Start with a letter or digit and use only letters, digits, hyphens, or underscores.';
  if (!requiredText(name, 200))
    errors.name =
      'Supply a name of 1 to 200 characters without control characters.';
  if (!requiredText(city, 100))
    errors.city =
      'Supply a city of 1 to 100 characters without control characters.';
  if (region && !requiredText(region, 100))
    errors.region =
      'Supply a region of at most 100 characters without control characters.';
  if (!/^[A-Za-z]{2}$/.test(country))
    errors.countryCode = 'Supply a two-letter ASCII country code.';

  return Object.keys(errors).length
    ? { issues: { fields: errors } }
    : {
        values: {
          code: code.toUpperCase(),
          name,
          city,
          region: region || null,
          countryCode: country.toUpperCase(),
        },
      };
}

export function storeChanges(
  store: Store,
  values: CreateStoreRequest,
): UpdateStoreRequest {
  const changes: UpdateStoreRequest = {};
  if (values.name !== store.name) changes.name = values.name;
  if (values.city !== store.city) changes.city = values.city;
  if (values.countryCode !== store.countryCode)
    changes.countryCode = values.countryCode;
  const region = values.region ?? null;
  if (region !== store.region) changes.region = region;
  return changes;
}

export function storeWriteIssues(
  error: unknown,
  editing: boolean,
): StoreIssues {
  if (!(error instanceof ApiError))
    return { fields: {}, summary: 'Couldn’t save the store.' };
  if (error.status === 403)
    return {
      fields: {},
      summary: 'You don’t have permission to change this store.',
    };
  if (error.code === 'store-code-conflict' && !editing)
    return { fields: { code: error.message } };

  const errors: StoreIssues['fields'] = {};
  const other: string[] = [];
  for (const [name, messages] of Object.entries(error.errors ?? {})) {
    const field = fields.find(
      (candidate) => candidate.toLowerCase() === name.toLowerCase(),
    );
    if (field && !(editing && field === 'code') && messages.length)
      errors[field] = messages.join(' ');
    else other.push(...messages);
  }
  return {
    fields: errors,
    summary:
      other.join(' ') ||
      (Object.keys(errors).length ? undefined : error.message),
  };
}
