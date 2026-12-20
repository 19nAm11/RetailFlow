import { workspacePath } from './paths';

const protocolParams = [
  'code',
  'state',
  'session_state',
  'iss',
  'error',
  'error_description',
  'error_uri',
  'access_token',
  'id_token',
  'refresh_token',
  'token_type',
  'expires_in',
];

export function safeReturnPath(value: unknown) {
  if (
    typeof value !== 'string' ||
    value.length > 2048 ||
    !value.startsWith('/') ||
    value.startsWith('//') ||
    value.includes('\\') ||
    Array.from(value).some((character) => {
      const code = character.charCodeAt(0);
      return code <= 32 || code === 127;
    })
  )
    return '/app';
  const url = URL.parse(value, 'https://retailflow.invalid');
  if (!url || url.origin !== 'https://retailflow.invalid') return '/app';
  const path = workspacePath(url.pathname);
  if (!path) return '/app';
  for (const name of new Set(url.searchParams.keys())) {
    if (protocolParams.includes(name.toLowerCase()))
      url.searchParams.delete(name);
  }
  const hash = /^#[a-z][\w-]*$/i.test(url.hash) ? url.hash : '';
  return `${path}${url.search}${hash}`;
}

export function signInPath(value: unknown, expired = false) {
  const returnTo = safeReturnPath(value);
  const params = new URLSearchParams();
  if (returnTo !== '/app') params.set('returnTo', returnTo);
  if (expired) params.set('reason', 'session-expired');
  return params.size ? `/login?${params}` : '/login';
}
