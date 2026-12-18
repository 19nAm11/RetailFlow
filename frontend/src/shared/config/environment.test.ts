import { describe, expect, it } from 'vitest';
import { readOidcConfig } from '@/shared/config/environment';

const settings = {
  VITE_OIDC_ISSUER: 'https://localhost:8443/realms/retailflow-dev/',
  VITE_OIDC_CLIENT_ID: 'retailflow-web-local',
  VITE_OIDC_AUDIENCE: 'retailflow-api-local',
};

describe('OIDC configuration', () => {
  it('allows the app to start without an identity provider', () => {
    expect(readOidcConfig({})).toBeNull();
  });

  it('preserves the exact configured issuer path and trailing slash', () => {
    expect(readOidcConfig(settings)).toEqual({
      issuer: settings.VITE_OIDC_ISSUER,
      clientId: settings.VITE_OIDC_CLIENT_ID,
      audience: settings.VITE_OIDC_AUDIENCE,
      provider: 'keycloak',
    });
  });

  it('rejects incomplete configuration', () => {
    expect(() =>
      readOidcConfig({ ...settings, VITE_OIDC_AUDIENCE: ' ' }),
    ).toThrow('together');
  });

  it.each([
    'http://localhost:8443',
    'https://local:secret@localhost',
    'https://localhost?test=1',
  ])('rejects an invalid issuer %s', (issuer) => {
    expect(() =>
      readOidcConfig({ ...settings, VITE_OIDC_ISSUER: issuer }),
    ).toThrow('HTTPS URL');
  });
});
