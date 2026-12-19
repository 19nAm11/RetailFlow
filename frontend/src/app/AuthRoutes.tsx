import { Warehouse } from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import {
  Link,
  Navigate,
  Outlet,
  useLocation,
  useNavigate,
  useSearchParams,
} from 'react-router';
import { safeReturnPath, signInPath } from '@/shared/auth/returnPath';
import {
  beginSignIn,
  checkAccount,
  finishSignIn,
  signOut,
  useSession,
} from '@/shared/auth/session';
import { Button } from '@/shared/ui/controls';
import { Notice } from '@/shared/ui/feedback';
import { RetryButton } from '@/shared/ui/requestFeedback';
import { useOnlineStatus } from '@/shared/network/useOnlineStatus';
import styles from './auth.module.css';

function AuthCard({
  title,
  description,
  children,
}: {
  title: string;
  description: string;
  children?: ReactNode;
}) {
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    document.title = `${title} | RetailFlow`;
    heading.current?.focus();
  }, [title]);
  return (
    <main id="main-content" tabIndex={-1} className={styles.page}>
      <section className={styles.card} aria-labelledby="auth-title">
        <div className={styles.brand}>
          <span>
            <Warehouse size={21} aria-hidden="true" />
          </span>{' '}
          RetailFlow
        </div>
        <h1 id="auth-title" ref={heading} tabIndex={-1}>
          {title}
        </h1>
        <p>{description}</p>
        {children && <div className={styles.actions}>{children}</div>}
      </section>
    </main>
  );
}

function ConfigurationRequired() {
  return (
    <AuthCard
      title="Sign-in unavailable"
      description="RetailFlow’s identity provider is unavailable or hasn’t been configured. Contact your administrator."
    />
  );
}

export function RequireSample() {
  const session = useSession();
  return session.kind === 'demo' ? <Outlet /> : <Navigate to="/" replace />;
}

export function RequireSession() {
  const session = useSession();
  const { pathname, search, hash } = useLocation();
  const returnTo = `${pathname}${search}${hash}`;
  if (session.kind === 'authenticated') return <Outlet />;

  if (session.kind === 'signing-out' || session.kind === 'logout-error')
    return <Navigate to="/signed-out" replace />;
  if (session.kind === 'checking')
    return (
      <AuthCard
        title="Checking your account"
        description="RetailFlow is verifying your access."
      />
    );
  if (session.kind === 'forbidden') {
    return (
      <AuthCard
        title="Access denied"
        description="Your identity is signed in, but this account doesn’t have access to RetailFlow. Contact an administrator."
      >
        <Button onClick={() => void signOut()}>Sign out</Button>
      </AuthCard>
    );
  }
  if (session.kind === 'unavailable') {
    return (
      <AuthCard
        title="Couldn’t verify access"
        description="RetailFlow couldn’t load your account. Check your connection and try again."
      >
        <div className={styles.buttons}>
          <RetryButton onRetry={checkAccount} />
          <Button onClick={() => void signOut()}>Sign out</Button>
        </div>
      </AuthCard>
    );
  }
  return (
    <Navigate to={signInPath(returnTo, session.kind === 'expired')} replace />
  );
}

export function SignInPage() {
  const session = useSession();
  const [params] = useSearchParams();
  const returnTo = safeReturnPath(params.get('returnTo'));
  const [pending, setPending] = useState(false);
  const [failed, setFailed] = useState(false);
  const online = useOnlineStatus();
  if (
    session.kind === 'authenticated' ||
    session.kind === 'forbidden' ||
    session.kind === 'unavailable' ||
    session.kind === 'checking'
  )
    return <Navigate to={returnTo} replace />;
  if (session.kind === 'unconfigured' || session.kind === 'demo')
    return <ConfigurationRequired />;
  if (session.kind === 'signing-out')
    return <Navigate to="/signed-out" replace />;
  const expired =
    session.kind === 'expired' || params.get('reason') === 'session-expired';
  return (
    <AuthCard
      title={expired ? 'Sign in again' : 'Sign in to RetailFlow'}
      description={
        expired
          ? 'Your session has ended. Sign in to return to your workspace.'
          : 'Continue with your organization’s identity provider.'
      }
    >
      {failed && (
        <div role="alert">
          <Notice tone="danger">
            RetailFlow couldn’t reach your sign-in provider. Try again.
          </Notice>
        </div>
      )}
      <Button
        variant="primary"
        disabled={pending || !online}
        onClick={async () => {
          setFailed(false);
          setPending(true);
          try {
            await beginSignIn(returnTo);
          } catch {
            setFailed(true);
            setPending(false);
          }
        }}
      >
        {pending ? 'Opening sign-in…' : 'Continue to sign in'}
      </Button>
    </AuthCard>
  );
}

export function AuthCallback() {
  const navigate = useNavigate();
  const [failed, setFailed] = useState(false);
  useEffect(() => {
    let active = true;
    void finishSignIn().then(
      (target) => {
        if (active) void navigate(target, { replace: true });
      },
      () => {
        if (active) setFailed(true);
      },
    );
    return () => {
      active = false;
    };
  }, [navigate]);

  if (failed)
    return (
      <AuthCard
        title="Sign-in didn’t complete"
        description="The sign-in response was cancelled, expired, or invalid. Start a new sign-in to continue."
      >
        <Link className={styles.link} to="/login" replace>
          Back to sign in
        </Link>
      </AuthCard>
    );
  return (
    <AuthCard
      title="Completing sign-in"
      description="RetailFlow is verifying your session."
    />
  );
}

export function SignedOutPage() {
  const session = useSession();
  const { search, hash } = useLocation();
  const providerError = new URLSearchParams(search).has('error');
  useEffect(() => {
    if (search || hash)
      window.history.replaceState(window.history.state, '', '/signed-out');
  }, [search, hash]);
  if (session.kind === 'authenticated') return <Navigate to="/app" replace />;
  if (session.kind === 'signing-out')
    return (
      <AuthCard
        title="Signing out"
        description="RetailFlow has cleared its session and is opening provider sign-out."
      />
    );
  return (
    <AuthCard
      title="Signed out"
      description={
        session.kind === 'logout-error' || providerError
          ? 'RetailFlow cleared your session. Your identity provider’s sign-out could not be confirmed.'
          : 'Your RetailFlow session has ended.'
      }
    >
      <Link className={styles.link} to="/login" replace>
        Sign in again
      </Link>
    </AuthCard>
  );
}
