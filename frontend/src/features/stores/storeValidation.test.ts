import { describe, expect, it } from 'vitest';
import { ApiError } from '@/shared/api/client';
import type { Store } from '@/shared/api/client';
import {
  storeChanges,
  storeWriteIssues,
  validateStore,
} from './storeValidation';
import type { StoreDraft, StoreField } from './storeValidation';

const valid: StoreDraft = {
  code: ' north_2-west ',
  name: ' North Market ',
  city: ' Montréal ',
  region: '\u0085',
  countryCode: ' ca ',
};

describe('Store form validation', () => {
  it('normalizes fields as the API does and sends a blank region as null', () => {
    const result = validateStore(valid, false);
    expect(result).toEqual({
      values: {
        code: 'NORTH_2-WEST',
        name: 'North Market',
        city: 'Montréal',
        region: null,
        countryCode: 'CA',
      },
    });
  });

  it.each<[StoreField, string]>([
    ['code', ''],
    ['code', '_north'],
    ['code', 'A B'],
    ['code', 'é01'],
    ['code', 'A'.repeat(65)],
    ['name', '\u0085'],
    ['name', 'N\u0085orth'],
    ['name', 'x'.repeat(201)],
    ['name', '😀'.repeat(101)],
    ['city', '  '],
    ['city', 'A\u0000B'],
    ['city', 'x'.repeat(101)],
    ['region', 'A\u007fB'],
    ['region', 'x'.repeat(101)],
    ['countryCode', '  '],
    ['countryCode', 'USA'],
    ['countryCode', 'ß'],
    ['countryCode', 'U1'],
  ])('rejects invalid %s %j', (field, value) => {
    expect(validateStore({ ...valid, [field]: value }, false)).toHaveProperty([
      'issues',
      'fields',
      field,
    ]);
  });

  it('accepts exact limits after trimming', () => {
    expect(
      validateStore(
        {
          code: ` ${'a'.repeat(64)} `,
          name: '😀'.repeat(100),
          city: 'x'.repeat(100),
          region: 'y'.repeat(100),
          countryCode: 'us',
        },
        false,
      ),
    ).toHaveProperty('values');
  });

  it('edits only changed mutable fields and clears an existing region', () => {
    const store: Store = {
      id: 'id',
      code: 'NORTH',
      name: 'North Market',
      city: 'Montréal',
      region: 'QC',
      countryCode: 'CA',
      isActive: true,
      createdAt: '2026-12-01',
      updatedAt: '2026-12-01',
    };
    const result = validateStore({ ...valid, code: '' }, true);
    if (!('values' in result)) throw new Error('Expected valid fields');
    expect(storeChanges(store, result.values)).toEqual({ region: null });
    expect(storeChanges(store, { ...result.values, region: 'QC' })).toEqual({});
  });

  it('keeps all server messages and puts unknown fields in the summary', () => {
    const error = new ApiError('http', 'Invalid values', {
      status: 400,
      errors: {
        CountryCode: ['First message.', 'Second message.'],
        body: ['Body message.'],
      },
    });
    expect(storeWriteIssues(error, false)).toEqual({
      fields: { countryCode: 'First message. Second message.' },
      summary: 'Body message.',
    });
  });

  it('associates duplicate codes with the code field and preserves form-level conflicts', () => {
    expect(
      storeWriteIssues(
        new ApiError('http', 'Already in use.', {
          status: 409,
          code: 'store-code-conflict',
        }),
        false,
      ),
    ).toEqual({ fields: { code: 'Already in use.' } });
    expect(
      storeWriteIssues(
        new ApiError('http', 'Read current state.', {
          status: 409,
          code: 'store-update-conflict',
        }),
        true,
      ),
    ).toMatchObject({ summary: 'Read current state.' });
    expect(
      storeWriteIssues(
        new ApiError('http', 'Forbidden', { status: 403 }),
        true,
      ),
    ).toMatchObject({
      summary: 'You don’t have permission to change this store.',
    });
  });
});
