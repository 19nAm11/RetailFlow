// @vitest-environment jsdom
import { act, useState } from 'react';
import type { ComponentProps } from 'react';
import { createRoot } from 'react-dom/client';
import type { Root } from 'react-dom/client';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { ProductDetails } from '@/shared/api/contracts';
import { ApiError, httpError } from '@/shared/api/errors';
import { ProductForm } from './ProductForm';
import { productChanges } from './productValidation';
import type { ProductField } from './productValidation';

type Props = Omit<ComponentProps<typeof ProductForm>, 'busy' | 'onBusyChange'>;
const existing: ProductDetails = {
  id: '59938d8a-ee70-4f8c-aee9-e4c6e325d111',
  sku: 'MUG-01',
  name: 'Travel mug',
  unitPrice: '19.25',
  description: 'Insulated',
  currency: 'USD',
  isActive: true,
  createdAt: '2026-12-15T00:00:00Z',
  updatedAt: '2026-12-15T00:00:00Z',
};

function FormHarness(props: Props) {
  const [busy, setBusy] = useState(false);
  return <ProductForm {...props} busy={busy} onBusyChange={setBusy} />;
}

describe('ProductForm', () => {
  let target: HTMLDivElement;
  let root: Root;

  beforeEach(() => {
    vi.stubGlobal('IS_REACT_ACT_ENVIRONMENT', true);
    target = document.body.appendChild(document.createElement('div'));
    root = createRoot(target);
  });

  afterEach(async () => {
    await act(() => root.unmount());
    target.remove();
    vi.unstubAllGlobals();
  });

  const render = (props: Props) =>
    act(() => root.render(<FormHarness {...props} />));
  const field = (name: ProductField) =>
    target.querySelector<HTMLInputElement | HTMLTextAreaElement>(
      `[name="${name}"]`,
    )!;
  const form = () => target.querySelector('form')!;
  const submit = () =>
    act(async () => {
      form().requestSubmit();
    });
  const button = (name: string) =>
    Array.from(form().querySelectorAll('button')).find(
      (item) => item.textContent === name,
    )!;

  it('labels required fields and focuses the first invalid field', async () => {
    const onSave = vi.fn<Props['onSave']>();
    await render({ onSave, onCancel: vi.fn() });

    for (const name of ['sku', 'name', 'unitPrice'] as const) {
      const input = field(name) as HTMLInputElement;
      expect(input.labels).toHaveLength(1);
      expect(input.required).toBe(true);
    }
    expect(field('unitPrice').inputMode).toBe('decimal');

    await submit();
    expect(onSave).not.toHaveBeenCalled();
    expect(document.activeElement).toBe(field('sku'));
    const price = field('unitPrice');
    expect(price.getAttribute('aria-invalid')).toBe('true');
    const described = (price.getAttribute('aria-describedby') ?? '').split(' ');
    expect(
      described.map((id) => document.getElementById(id)?.textContent),
    ).toEqual([
      'Use a period and up to two decimal places.',
      'Enter a unit price.',
    ]);
  });

  it.each(['-0.01', '1.005', '1e2', '1,50', '10000000000.00'])(
    'rejects price input %s',
    async (price) => {
      const onSave = vi.fn<Props['onSave']>();
      await render({ onSave, onCancel: vi.fn() });
      field('sku').value = 'MUG-01';
      field('name').value = 'Travel mug';
      field('unitPrice').value = price;
      await submit();
      expect(onSave).not.toHaveBeenCalled();
      expect(document.activeElement).toBe(field('unitPrice'));
      expect(field('unitPrice').value).toBe(price);
    },
  );

  it('keeps the create draft and focuses the SKU when the API reports a duplicate', async () => {
    const onSave = vi
      .fn<Props['onSave']>()
      .mockRejectedValueOnce(
        new ApiError('http', 'A product with this SKU already exists.', {
          status: 409,
          code: 'product-sku-conflict',
        }),
      )
      .mockResolvedValueOnce(undefined);
    await render({ onSave, onCancel: vi.fn() });
    field('sku').value = 'mug-01';
    field('name').value = ' Travel mug ';
    field('unitPrice').value = '9999999999.99';
    field('description').value = 'My draft';
    await submit();
    expect(document.activeElement).toBe(field('sku'));
    expect(target.textContent).toContain(
      'A product with this SKU already exists.',
    );
    expect(field('name').value).toBe(' Travel mug ');
    expect(field('unitPrice').value).toBe('9999999999.99');
    expect(field('description').value).toBe('My draft');
    field('sku').value = 'mug-02';
    await submit();
    expect(onSave).toHaveBeenLastCalledWith(
      {
        sku: 'mug-02',
        name: 'Travel mug',
        unitPrice: '9999999999.99',
        description: 'My draft',
      },
      undefined,
    );
  });

  it('keeps a draft and focuses a safe summary after an unexpected API failure', async () => {
    const failure = await httpError(
      new Response(
        JSON.stringify({
          code: 'internal-error',
          detail: 'Private database connection string',
          errors: { sku: ['Private account data'] },
        }),
        {
          status: 500,
          headers: { 'Content-Type': 'application/problem+json' },
        },
      ),
    );
    const onSave = vi.fn<Props['onSave']>().mockRejectedValueOnce(failure);
    await render({ onSave, onCancel: vi.fn() });
    field('sku').value = 'MUG-01';
    field('name').value = 'Travel mug';
    field('unitPrice').value = '19.25';
    await submit();

    const alert = target.querySelector('[role="alert"]');
    expect(document.activeElement).toBe(alert);
    expect(alert?.textContent).toContain(
      'RetailFlow couldn’t complete the request.',
    );
    expect(target.textContent).not.toContain('Private');
    expect(field('name').value).toBe('Travel mug');
    expect(onSave).toHaveBeenCalledOnce();
  });

  it('treats SKU as read-only and reviews a conflict without overwriting untouched fields', async () => {
    const onSave = vi
      .fn<Props['onSave']>()
      .mockRejectedValueOnce(
        new ApiError('http', 'The product changed during the update.', {
          status: 409,
          code: 'product-update-conflict',
        }),
      )
      .mockResolvedValueOnce(undefined);
    const onReadLatest = vi
      .fn()
      .mockResolvedValue({ ...existing, name: 'New server name' });
    await render({
      product: existing,
      onCancel: vi.fn(),
      onSave,
      onReadLatest,
    });
    expect((field('sku') as HTMLInputElement).readOnly).toBe(true);
    field('description').value = '';
    field('unitPrice').value = '0';
    await submit();
    expect(button('Save changes').disabled).toBe(true);
    await act(async () => button('Review current product').click());
    expect(target.querySelector('[role="status"]')?.textContent).toContain(
      'New server name',
    );
    expect(field('description').value).toBe('');
    expect(field('unitPrice').value).toBe('0');
    await submit();
    const [values, original] = onSave.mock.lastCall!;
    expect(productChanges(original!, values)).toEqual({
      description: null,
      unitPrice: '0.00',
    });
  });
});
