import { isResourceId } from '../api/resourceId.ts';

export const demoPaths = [
  '/demo',
  '/demo/stores',
  '/demo/products',
  '/demo/inventory',
  '/demo/orders',
  '/demo/analytics',
] as const;
export const publicPaths = [
  '/',
  '/features',
  '/architecture',
  ...demoPaths,
  '/login',
  '/register',
];
export const samplePaths = [
  '',
  '/stores',
  '/products',
  '/inventory',
  '/orders',
  '/analytics',
];

export function workspacePath(pathname: string) {
  const path = pathname.replace(/\/+$/, '');
  const suffix = path.replace(/^\/app(?=\/|$)/, '');
  if (suffix === '/overview') return '/app';
  if (
    samplePaths.includes(suffix) ||
    ['/settings', '/orders/new', '/inventory/movements'].includes(suffix)
  )
    return '/app' + suffix;
  const detail = /^\/(?:orders|stores)\/([^/]+)$/.exec(suffix);
  return detail && isResourceId(detail[1]!) ? '/app' + suffix : null;
}

export function isPage(pathname: string, sample: boolean) {
  const path = pathname.replace(/\/+$/, '') || '/';
  return (
    publicPaths.includes(path) ||
    ['/sign-in', '/auth/callback', '/signed-out'].includes(path) ||
    !!workspacePath(path) ||
    (sample && samplePaths.some((suffix) => path === '/sample' + suffix))
  );
}
