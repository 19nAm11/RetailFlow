export function readApiBaseUrl(value?: string) {
  const path = value?.trim() || '/api/v1';
  if (!/^\/[a-z0-9_-]+(?:\/[a-z0-9_-]+)*\/?$/i.test(path)) {
    throw new Error(
      'VITE_API_BASE_URL must be a same-origin path such as /api/v1.',
    );
  }
  return path.replace(/\/$/, '');
}

export function readOidcConfig(
  env: Readonly<Record<string, string | undefined>>,
) {
  const issuer = env.VITE_OIDC_ISSUER?.trim();
  const clientId = env.VITE_OIDC_CLIENT_ID?.trim();
  const audience = env.VITE_OIDC_AUDIENCE?.trim();
  const provider = env.VITE_OIDC_PROVIDER?.trim() || 'keycloak';

  if (!issuer && !clientId && !audience) {
    return null;
  }

  if (!issuer || !clientId || !audience) {
    throw new Error(
      'Set VITE_OIDC_ISSUER, VITE_OIDC_CLIENT_ID, and VITE_OIDC_AUDIENCE together.',
    );
  }
  if (provider !== 'keycloak' && provider !== 'auth0') {
    throw new Error('VITE_OIDC_PROVIDER must be keycloak or auth0.');
  }

  const url = URL.parse(issuer);
  if (
    url?.protocol !== 'https:' ||
    url.username ||
    url.password ||
    url.search ||
    url.hash
  ) {
    throw new Error(
      'VITE_OIDC_ISSUER must be an HTTPS URL without credentials, a query, or a fragment.',
    );
  }

  return { issuer, clientId, audience, provider } as const;
}
