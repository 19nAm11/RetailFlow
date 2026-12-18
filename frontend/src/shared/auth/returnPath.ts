import { isResourceId } from '@/shared/api/resourceId';

const workspacePaths = new Set([
  '/',
  '/overview',
  '/stores',
  '/products',
  '/inventory',
  '/inventory/movements',
  '/orders',
  '/orders/new',
  '/analytics',
]);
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
    return '/';
  const url = URL.parse(value, 'https://retailflow.invalid');
  if (!url || url.origin !== 'https://retailflow.invalid') return '/';
  const path = url.pathname.replace(/\/+$/, '') || '/';
  if (
    !workspacePaths.has(path) &&
    !(
      (path.startsWith('/stores/') &&
        isResourceId(path.slice('/stores/'.length))) ||
      (path.startsWith('/orders/') &&
        isResourceId(path.slice('/orders/'.length)))
    )
  )
    return '/';
  for (const param of protocolParams) url.searchParams.delete(param);
  const hash = /^#[a-z][\w-]*$/i.test(url.hash) ? url.hash : '';
  return `${url.pathname}${url.search}${hash}`;
}

export function signInPath(value: unknown, expired = false) {
  const returnTo = safeReturnPath(value);
  const params = new URLSearchParams();
  if (returnTo !== '/') params.set('returnTo', returnTo);
  if (expired) params.set('reason', 'session-expired');
  return params.size ? `/sign-in?${params}` : '/sign-in';
}
