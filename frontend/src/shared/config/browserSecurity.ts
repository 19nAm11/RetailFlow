// Vite consumes these settings at startup and build time.
const browserKeys = [
  'VITE_API_BASE_URL',
  'VITE_OIDC_PROVIDER',
  'VITE_OIDC_ISSUER',
  'VITE_OIDC_CLIENT_ID',
  'VITE_OIDC_AUDIENCE',
  'VITE_DEMO_MODE',
];

export function publicEnvironment(
  env: Readonly<Record<string, string | undefined>>,
) {
  if (
    Object.keys(env).some(
      (key) =>
        key.startsWith('VITE_') &&
        key !== 'VITE_PUBLIC_SITE_URL' &&
        !browserKeys.includes(key),
    )
  ) {
    throw new Error(
      'Unexpected VITE_ setting. Only documented public settings are allowed.',
    );
  }
  return Object.fromEntries(
    browserKeys
      .filter((key) => env[key] !== undefined)
      .map((key) => [`import.meta.env.${key}`, JSON.stringify(env[key])]),
  );
}

export function devApiTarget(value?: string) {
  const url = new URL(value?.trim() || 'http://127.0.0.1:5080');
  const local = ['localhost', '127.0.0.1', '[::1]'].includes(url.hostname);
  if (
    (url.protocol !== 'https:' && !(local && url.protocol === 'http:')) ||
    url.username ||
    url.password ||
    url.pathname !== '/' ||
    url.search ||
    url.hash
  ) {
    throw new Error(
      'DEV_API_PROXY_TARGET must be an HTTPS origin or local loopback HTTP origin.',
    );
  }
  return url.origin;
}

export function connectionPolicy(issuer?: string) {
  const url = issuer?.trim() ? new URL(issuer) : null;
  if (
    url &&
    (url.username ||
      url.password ||
      url.search ||
      url.hash ||
      !/^https:\/\/(?:[a-z0-9.-]+|\[[a-f0-9:]+\])(?::\d+)?$/.test(url.origin))
  ) {
    throw new Error('VITE_OIDC_ISSUER must identify an HTTPS provider.');
  }

  // Radix injects styles and charts set inline dimensions. Scripts remain same-origin.
  return [
    "default-src 'self'",
    "object-src 'none'",
    "frame-src 'none'",
    "style-src 'self' 'unsafe-inline'",
    "img-src 'self' data:",
    "connect-src 'self'" + (url ? ' ' + url.origin : ''),
  ].join('; ');
}
