import { describe, expect, it } from 'vitest';
import {
  connectionPolicy,
  devApiTarget,
  publicEnvironment,
} from './browserSecurity';

describe('frontend HTTP boundary', () => {
  it('exposes only public runtime fields to client modules', () => {
    expect(
      publicEnvironment({
        VITE_OIDC_CLIENT_ID: 'public-spa',
        VITE_PUBLIC_SITE_URL: 'https://website.example.test',
        DEV_TLS_KEY_FILE: 'private-path',
        Database__ConnectionString: 'server-only',
      }),
    ).toEqual({ 'import.meta.env.VITE_OIDC_CLIENT_ID': '"public-spa"' });
  });

  it('rejects accidental client secrets without echoing input', () => {
    expect(() =>
      publicEnvironment({ VITE_OIDC_CLIENT_SECRET: 'sensitive-input' }),
    ).toThrow(
      /^Unexpected VITE_ setting\. Only documented public settings are allowed\.$/,
    );
  });

  it('limits browser connections to the site and configured identity origin', () => {
    expect(connectionPolicy()).toMatch(/connect-src 'self'$/);
    expect(connectionPolicy('https://localhost:8443/realms/local')).toMatch(
      /connect-src 'self' https:\/\/localhost:8443$/,
    );
  });

  it.each([
    'https://*.example.test',
    'https://identity.example.test;unsafe',
    'https://user@identity.example.test',
    'http://localhost:8443',
  ])('rejects an unsafe policy origin %s', (issuer) => {
    expect(() => connectionPolicy(issuer)).toThrow();
  });

  it('permits loopback HTTP and remote HTTPS API targets', () => {
    expect(devApiTarget()).toBe('http://127.0.0.1:5080');
    expect(devApiTarget('http://[::1]:5000')).toBe('http://[::1]:5000');
    expect(devApiTarget('https://api.example.test/')).toBe(
      'https://api.example.test',
    );
  });

  it.each([
    'http://localhost.other.test',
    'http://192.0.2.1',
    'https://user@api.example.test',
    'https://api.example.test/other',
    'file:///tmp/test',
  ])('rejects an unsafe development proxy target %s', (target) => {
    expect(() => devApiTarget(target)).toThrow();
  });
});
