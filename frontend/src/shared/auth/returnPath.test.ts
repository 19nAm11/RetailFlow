import { describe, expect, it } from 'vitest';
import { safeReturnPath, signInPath } from './returnPath';

describe('authentication return paths', () => {
  it('preserves a workspace route, query and local anchor', () => {
    expect(safeReturnPath('/inventory?store=queens-north#main-content')).toBe(
      '/inventory?store=queens-north#main-content',
    );
    expect(signInPath('/orders?store=brooklyn-central')).toBe(
      '/sign-in?returnTo=%2Forders%3Fstore%3Dbrooklyn-central',
    );
    expect(safeReturnPath('/inventory/movements?store=abc&kind=receipt')).toBe(
      '/inventory/movements?store=abc&kind=receipt',
    );
    expect(
      safeReturnPath(
        '/orders/f7d83b4d-c7f9-4b29-846a-1e0a0d0316c3?status=confirmed',
      ),
    ).toBe('/orders/f7d83b4d-c7f9-4b29-846a-1e0a0d0316c3?status=confirmed');
  });
  it.each([
    'https://outside.test/orders',
    '//outside.test/orders',
    '/\\outside.test/orders',
    '/%2f%2foutside.test',
    '/auth/callback?code=example',
    '/signed-out',
    '/unknown',
    '/\n/orders',
  ])('rejects unauthorized return target %s', (value) =>
    expect(safeReturnPath(value)).toBe('/'),
  );
  it('drops callback parameters and token fragments', () => {
    expect(
      safeReturnPath(
        '/orders?store=queens-north&code=example&state=example#access_token=example',
      ),
    ).toBe('/orders?store=queens-north');
  });
});
