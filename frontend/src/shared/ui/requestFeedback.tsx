import { useRef, useState } from 'react';
import type { ComponentPropsWithRef, ReactNode } from 'react';
import { ApiError, safeReference } from '@/shared/api/errors';
import { useOnlineStatus } from '@/shared/network/useOnlineStatus';
import { Button } from './controls';
import { Notice } from './feedback';
import styles from './requestFeedback.module.css';

export function ConnectionNotice() {
  const online = useOnlineStatus();
  return (
    <div role="status" aria-atomic="true">
      {!online && (
        <div className={styles.connection}>
          <Notice tone="warning">
            You’re offline. Reconnect to load or save data.
          </Notice>
        </div>
      )}
    </div>
  );
}

export function RetryButton({
  onRetry,
  children = 'Try again',
  disabled = false,
  label,
}: {
  onRetry: () => void | Promise<unknown>;
  children?: ReactNode;
  disabled?: boolean;
  label?: string;
}) {
  const online = useOnlineStatus();
  const [pending, setPending] = useState(false);
  const [failed, setFailed] = useState(false);
  const running = useRef(false);

  async function retry() {
    if (!online || disabled || running.current) return;
    running.current = true;
    setPending(true);
    setFailed(false);
    try {
      await onRetry();
    } catch {
      setFailed(true);
    } finally {
      running.current = false;
      setPending(false);
    }
  }

  return (
    <>
      <Button
        aria-label={label}
        disabled={disabled || !online || pending}
        onClick={() => void retry()}
      >
        {pending ? 'Retrying…' : children}
      </Button>
      {failed && (
        <div role="alert">
          <Notice tone="danger">The retry couldn’t finish. Try again.</Notice>
        </div>
      )}
    </>
  );
}

export function FormError({
  ref,
  children,
}: Pick<ComponentPropsWithRef<'div'>, 'ref' | 'children'>) {
  return (
    <div role="alert" tabIndex={-1} ref={ref}>
      <Notice tone="danger">{children}</Notice>
    </div>
  );
}

export function ReadError({
  error,
  message,
  deniedMessage,
  missingMessage,
  onRetry,
  retryLabel,
  disabled,
}: {
  error: unknown;
  message: string;
  deniedMessage?: string;
  missingMessage?: string;
  onRetry?: () => void | Promise<unknown>;
  retryLabel?: string;
  disabled?: boolean;
}) {
  const online = useOnlineStatus();
  const api = error instanceof ApiError ? error : undefined;
  const reference = safeReference(api?.correlationId);
  const forbidden = api?.status === 403;
  const missing = api?.status === 404;
  const temporary = api?.kind === 'network' || api?.kind === 'offline';
  const text = forbidden
    ? (deniedMessage ?? 'You don’t have permission to view this information.')
    : missing
      ? (missingMessage ?? 'This item could not be found.')
      : temporary && !online
        ? 'You’re offline. Reconnect before trying again.'
        : api?.kind === 'offline'
          ? 'The connection is back. Try loading this again.'
          : api?.kind === 'network'
            ? 'Could not reach RetailFlow. Check your connection and try again.'
            : message;
  return (
    <div className={styles.readError}>
      <div role="alert">
        <Notice tone={forbidden || missing ? 'warning' : 'danger'}>
          {text}
          {reference && (
            <small className={styles.reference}>Reference {reference}</small>
          )}
        </Notice>
      </div>
      {!forbidden && !missing && onRetry && (
        <div>
          <RetryButton onRetry={onRetry} disabled={disabled}>
            {retryLabel}
          </RetryButton>
        </div>
      )}
    </div>
  );
}
