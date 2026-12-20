import {
  InMemoryWebStorage,
  UserManager,
  WebStorageStateStore,
} from 'oidc-client-ts';
import type { User } from 'oidc-client-ts';
import { useSyncExternalStore } from 'react';
import { ApiError, createApiClient } from '@/shared/api/client';
import type { Account } from '@/shared/api/client';
import { readOidcConfig } from '@/shared/config/environment';
import { safeReturnPath } from './returnPath';

type SessionKind =
  | 'unconfigured'
  | 'demo'
  | 'anonymous'
  | 'expired'
  | 'checking'
  | 'pending'
  | 'verifyEmail'
  | 'completeProfile'
  | 'forbidden'
  | 'unavailable'
  | 'rate-limited'
  | 'signing-out'
  | 'logout-error';
type SessionState =
  | { kind: SessionKind }
  | { kind: 'authenticated'; account: Account; name: string };
type Config = NonNullable<ReturnType<typeof readOidcConfig>>;

let config: Config | null = null;
let manager: UserManager | undefined;
let state: SessionState = { kind: 'unconfigured' };
const listeners = new Set<() => void>();
let currentUser: User | null = null;
let accountCheck: AbortController | undefined;
let callback: Promise<string> | undefined;

function publish(next: SessionState) {
  state = next;
  for (const listener of listeners) listener();
}

try {
  config = readOidcConfig({
    VITE_OIDC_PROVIDER: import.meta.env.VITE_OIDC_PROVIDER,
    VITE_OIDC_ISSUER: import.meta.env.VITE_OIDC_ISSUER,
    VITE_OIDC_CLIENT_ID: import.meta.env.VITE_OIDC_CLIENT_ID,
    VITE_OIDC_AUDIENCE: import.meta.env.VITE_OIDC_AUDIENCE,
  });
  if (
    config &&
    window.isSecureContext &&
    (window.location.protocol === 'https:' || import.meta.env.DEV)
  ) {
    manager = new UserManager({
      authority: config.issuer,
      client_id: config.clientId,
      redirect_uri: `${window.location.origin}/auth/callback`,
      post_logout_redirect_uri: `${window.location.origin}/signed-out`,
      response_type: 'code',
      response_mode: 'query',
      scope: 'openid profile',
      disablePKCE: false,
      automaticSilentRenew: false,
      monitorSession: false,
      loadUserInfo: false,
      revokeTokensOnSignout: false,
      redirectMethod: 'replace',
      staleStateAgeInSeconds: 600,
      requestTimeoutInSeconds: 10,
      userStore: new WebStorageStateStore({ store: new InMemoryWebStorage() }),
      stateStore: new WebStorageStateStore({
        store: window.sessionStorage,
        prefix: 'retailflow.oidc.',
      }),
    });
    state = { kind: 'anonymous' };
  } else if (
    !config &&
    import.meta.env.DEV &&
    import.meta.env.VITE_DEMO_MODE === 'true'
  ) {
    state = { kind: 'demo' };
  }
} catch {
  // Provider configuration and browser storage failures leave the workspace closed.
}

function clearSession(kind: SessionKind) {
  accountCheck?.abort();
  accountCheck = undefined;
  currentUser = null;
  publish({ kind });
}

function expireSession() {
  if (!currentUser) return;
  clearSession('expired');
  void manager?.removeUser().catch(() => {});
}

function accessToken() {
  if (!currentUser) return null;
  if (currentUser.expired !== false) {
    expireSession();
    return null;
  }
  return currentUser.access_token;
}

export const sessionApi = createApiClient({
  getAccessToken: accessToken,
  onUnauthorized: expireSession,
});

if (manager) {
  manager.events.addAccessTokenExpired(expireSession);
  document.addEventListener('visibilitychange', () => {
    if (!document.hidden) accessToken();
  });
  window.addEventListener('pageshow', () => {
    accessToken();
  });
}

async function verifyIssuer() {
  if (!manager || !config) throw new Error('OIDC is unavailable');
  if ((await manager.metadataService.getIssuer()) !== config.issuer)
    throw new Error('OIDC issuer mismatch');
  return { manager, config };
}

function requireHttpsEndpoint(value: string | undefined) {
  const endpoint = value ? URL.parse(value) : null;
  if (
    endpoint?.protocol !== 'https:' ||
    endpoint.username ||
    endpoint.password ||
    endpoint.hash
  ) {
    throw new Error('Invalid OIDC endpoint');
  }
}

export function providerAccountUrl() {
  return config?.provider === 'keycloak'
    ? config.issuer.replace(/\/$/, '') + '/account/'
    : null;
}

export async function beginSignIn(returnTo: unknown, recovery = false) {
  const { manager, config } = await verifyIssuer();
  requireHttpsEndpoint(
    await manager.metadataService.getAuthorizationEndpoint(),
  );
  requireHttpsEndpoint(await manager.metadataService.getTokenEndpoint());
  await manager.signinRedirect({
    prompt: recovery ? 'login' : undefined,
    nonce: crypto.randomUUID(),
    state: { returnTo: safeReturnPath(returnTo) },
    extraQueryParams:
      config.provider === 'auth0' ? { audience: config.audience } : {},
  });
}

function verifyUser(user: User, config: Config) {
  const { iss, aud, azp, exp, iat, sub } = user.profile;
  const audiences = typeof aud === 'string' ? [aud] : aud;
  const now = Math.floor(Date.now() / 1000);
  if (
    !user.id_token ||
    !user.access_token ||
    !Number.isFinite(user.expires_at) ||
    user.expired !== false ||
    iss !== config.issuer ||
    !Array.isArray(audiences) ||
    !audiences.includes(config.clientId) ||
    audiences.some((audience) => audience !== config.clientId) ||
    (azp !== undefined && azp !== config.clientId) ||
    typeof exp !== 'number' ||
    !Number.isFinite(exp) ||
    exp <= now ||
    typeof iat !== 'number' ||
    !Number.isFinite(iat) ||
    iat > now + 60 ||
    typeof sub !== 'string' ||
    !sub
  ) {
    throw new Error('Invalid OIDC identity');
  }
}

export async function checkAccount({ background = false } = {}) {
  if (!currentUser || !accessToken()) return;
  if (background && state.kind !== 'authenticated') return;
  const user = currentUser;
  accountCheck?.abort();
  const check = new AbortController();
  accountCheck = check;
  if (!background) publish({ kind: 'checking' });
  try {
    const options = {
      signal: AbortSignal.any([check.signal, AbortSignal.timeout(12000)]),
    };
    let account: Account;
    try {
      account = (await sessionApi.getAccount(options)).data;
    } catch (error) {
      // Never enroll on a background refresh, failed authentication or network error.
      if (
        background ||
        check.signal.aborted ||
        !(error instanceof ApiError) ||
        error.status !== 403 ||
        !accessToken()
      )
        throw error;
      const { data } = await sessionApi.acceptInvitation(options);
      if (!check.signal.aborted && accessToken())
        publish({ kind: data.status });
      return;
    }
    if (!check.signal.aborted && accessToken()) {
      const name =
        typeof user.profile.name === 'string'
          ? user.profile.name.trim().slice(0, 100)
          : '';
      publish({
        kind: 'authenticated',
        account,
        name: name || 'RetailFlow account',
      });
    }
  } catch (error) {
    if (
      !check.signal.aborted &&
      (!background || (error instanceof ApiError && error.status === 403))
    ) {
      publish({
        kind:
          error instanceof ApiError && error.status === 403
            ? 'forbidden'
            : error instanceof ApiError && error.status === 429
              ? 'rate-limited'
              : 'unavailable',
      });
    }
  } finally {
    if (accountCheck === check) accountCheck = undefined;
  }
}

export function finishSignIn() {
  if (!callback) {
    const url = window.location.href;
    // Keep the original callback only in memory while the SDK redeems it.
    window.history.replaceState(window.history.state, '', '/auth/callback');
    callback = redeemCallback(url);
  }
  return callback;
}

async function redeemCallback(url: string) {
  try {
    const { manager, config } = await verifyIssuer();
    requireHttpsEndpoint(await manager.metadataService.getTokenEndpoint());
    await manager.clearStaleState();
    const user = await manager.signinRedirectCallback(url);
    verifyUser(user, config);
    currentUser = user;
    await checkAccount();
    const context = user.state;
    return safeReturnPath(
      context && typeof context === 'object' && 'returnTo' in context
        ? context.returnTo
        : null,
    );
  } catch {
    clearSession(manager ? 'anonymous' : 'unconfigured');
    await manager?.removeUser().catch(() => {});
    throw new Error('Sign-in could not be completed.');
  }
}

export async function signOut() {
  if (!manager || state.kind === 'signing-out') return;
  const sid =
    config?.provider === 'auth0' ? currentUser?.profile.sid : undefined;
  clearSession('signing-out');
  try {
    // Clear SDK storage before building the URL so it cannot attach an ID token hint.
    await manager.removeUser();
    const { manager: provider } = await verifyIssuer();
    requireHttpsEndpoint(
      await provider.metadataService.getEndSessionEndpoint(),
    );
    await provider.signoutRedirect({
      extraQueryParams: typeof sid === 'string' ? { logout_hint: sid } : {},
    });
  } catch {
    publish({ kind: 'logout-error' });
  }
}

function subscribe(listener: () => void) {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

export function useSession() {
  return useSyncExternalStore(subscribe, () => state);
}
