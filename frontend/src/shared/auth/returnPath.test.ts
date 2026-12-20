import { describe, expect, it } from 'vitest';
import { safeReturnPath, signInPath } from './returnPath';

describe('authentication return paths', () => {
  it('preserves a workspace route, query and local anchor', () => {
    expect(
      safeReturnPath('/app/inventory?store=queens-north#main-content'),
    ).toBe('/app/inventory?store=queens-north#main-content');
    expect(signInPath('/orders?store=brooklyn-central')).toBe(
      '/login?returnTo=%2Fapp%2Forders%3Fstore%3Dbrooklyn-central',
    );
    expect(safeReturnPath('/inventory/movements?store=abc&kind=receipt')).toBe(
      '/app/inventory/movements?store=abc&kind=receipt',
    );
    expect(
      safeReturnPath(
        '/orders/f7d83b4d-c7f9-4b29-846a-1e0a0d0316c3?status=confirmed',
      ),
    ).toBe('/app/orders/f7d83b4d-c7f9-4b29-846a-1e0a0d0316c3?status=confirmed');
  });
  it.each([
    'https://outside.test/orders',
    '//outside.test/orders',
    '/\\outside.test/orders',
    '/%2f%2foutside.test',
    '/auth/callback?code=example',
    '/signed-out',
    '/unknown',
    '/login?returnTo=/login',
    '/sign-in',
    '/app/orders/not-an-id',
    '/app/../login',
    '/app/settings/extra',
    '/app//evil.test',
    '/sample',
    '/app/%2f%2fevil.test',
    '/app/analytics%0A',
    '/register',
    '/\n/orders',
  ])('rejects unauthorized return target %s', (value) =>
    expect(safeReturnPath(value)).toBe('/app'),
  );
  it('keeps legitimate destinations and uses a non-recursive default', () => {
    expect(signInPath('/app')).toBe('/login');
    expect(signInPath('/app/settings', true)).toBe(
      '/login?returnTo=%2Fapp%2Fsettings&reason=session-expired',
    );
    expect(safeReturnPath('/overview?store=north')).toBe('/app?store=north');
    expect(safeReturnPath('/app/orders/new')).toBe('/app/orders/new');
  });
  it('drops callback parameters and token fragments', () => {
    expect(
      safeReturnPath(
        '/orders?store=queens-north&code=example&state=example#access_token=example',
      ),
    ).toBe('/app/orders?store=queens-north');
  });
  it('strips mixed-case and encoded authentication parameters from restored links', () => {
    expect(
      safeReturnPath(
        '/app/orders?store=north&Access_Token=x&%43ode=y&STATE=z&ID_TOKEN=w',
      ),
    ).toBe('/app/orders?store=north');
  });
});
