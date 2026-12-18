import { useEffect, useRef, useState } from 'react';
import type { Order } from '@/shared/api/client';
import { ApiError } from '@/shared/api/errors';
import { sessionApi } from '@/shared/auth/session';
import { Button } from '@/shared/ui/controls';
import { Dialog, DialogClose } from '@/shared/ui/Dialog';
import { Notice } from '@/shared/ui/feedback';
import { FormError } from '@/shared/ui/requestFeedback';
import { useToast } from '@/shared/ui/useToast';
import styles from './OrdersList.module.css';

type Command = 'confirm' | 'cancel';
const commands = {
  confirm: {
    label: 'Confirm order',
    description:
      'Complete this sale and deduct the reserved units from physical stock.',
    result:
      'Order confirmed. The reserved units were deducted from on-hand stock.',
    failure: 'The order could not be confirmed.',
  },
  cancel: {
    label: 'Cancel order',
    description:
      'Cancel this order and release its reserved units back to available stock.',
    result: 'Order cancelled. The reserved units are available again.',
    failure: 'The order could not be cancelled.',
  },
} as const;
const terminalMessage = {
  confirmed: 'The order was already confirmed.',
  cancelled: 'The order was already cancelled.',
  expired: 'The reservation has expired.',
} as const;

function actionFailure(error: ApiError | undefined, current?: Order) {
  if (error?.kind === 'offline') return error.message;
  if (error?.status === 403)
    return 'You don’t have permission to change this order.';
  if (error?.status === 404)
    return 'This order could not be found or is outside your store access.';
  if (
    error?.code === 'order-expiry-reached' &&
    current?.status === 'reserved'
  ) {
    return 'The reservation deadline has passed. Expiration has yet to be recorded.';
  }
  if (error?.status === 409) {
    return current && current.status !== 'reserved'
      ? terminalMessage[current.status]
      : error.message;
  }
  if (current && current.status !== 'reserved') {
    return `The action’s response could not be verified. The server now shows the order as ${current.status}.`;
  }
  return 'RetailFlow could not confirm the action. Check the order’s current status before trying again.';
}

function deadlineReached(deadline: number) {
  return !Number.isFinite(deadline) || Date.now() >= deadline;
}

function useDeadline(deadline: number) {
  const [passed, setPassed] = useState(() => deadlineReached(deadline));
  useEffect(() => {
    let timer: number;
    function check() {
      if (deadlineReached(deadline)) setPassed(true);
      else
        timer = window.setTimeout(
          check,
          Math.min(deadline - Date.now(), 2_147_483_647),
        );
    }
    timer = window.setTimeout(check, 0);
    return () => window.clearTimeout(timer);
  }, [deadline]);
  return passed;
}

export function OrderActions({
  order,
  canWrite,
  onCommitted,
  onRefresh,
  focusSummary,
}: {
  order: Order;
  canWrite: boolean;
  onCommitted: (order: Order) => void;
  onRefresh: () => Promise<Order | undefined>;
  focusSummary: () => void;
}) {
  const toast = useToast();
  const [command, setCommand] = useState<Command>();
  const [busy, setBusy] = useState(false);
  const [denied, setDenied] = useState(false);
  const [serverExpired, setServerExpired] = useState(false);
  const [feedback, setFeedback] = useState<string>();
  const inFlight = useRef(false);
  const committed = useRef(false);
  const keep = useRef<HTMLButtonElement>(null);
  const feedbackRef = useRef<HTMLDivElement>(null);
  const deadline = Date.parse(order.expiresAt);
  const deadlinePassed = useDeadline(deadline) || serverExpired;
  const canAct =
    order.status === 'reserved' && canWrite && !denied && !deadlinePassed;

  async function execute(active: Command) {
    if (inFlight.current || !canAct || command !== active) return;
    if (deadlineReached(deadline)) {
      setServerExpired(true);
      return;
    }
    inFlight.current = true;
    setBusy(true);
    try {
      const { data } = await (active === 'confirm'
        ? sessionApi.confirmOrder(order.id)
        : sessionApi.cancelOrder(order.id));
      committed.current = true;
      toast({ text: commands[active].result });
      onCommitted(data);
    } catch (error) {
      const apiError = error instanceof ApiError ? error : undefined;
      if (apiError?.status === 403) setDenied(true);
      if (apiError?.code === 'order-expiry-reached') setServerExpired(true);
      const current =
        apiError?.kind === 'offline'
          ? undefined
          : await onRefresh().catch(() => undefined);
      const detail = actionFailure(apiError, current);
      setFeedback(
        apiError?.status === 409
          ? `${commands[active].failure} ${detail}`
          : detail,
      );
    } finally {
      setCommand(undefined);
      setBusy(false);
      inFlight.current = false;
    }
  }

  return (
    <>
      {feedback && <FormError ref={feedbackRef}>{feedback}</FormError>}
      {order.status === 'reserved' && deadlinePassed && (
        <Notice tone="warning">
          The reservation deadline has passed. Refresh the order to check its
          status.
        </Notice>
      )}
      {(canAct || command) && (
        <div className={styles.headingActions}>
          {(['confirm', 'cancel'] as const).map((action) => (
            <Dialog
              key={action}
              title={commands[action].label}
              description={commands[action].description}
              open={command === action}
              closeDisabled={busy}
              onOpenChange={(open) => {
                if (inFlight.current) return;
                if (open) {
                  committed.current = false;
                  setFeedback(undefined);
                  setCommand(action);
                } else setCommand(undefined);
              }}
              onOpenAutoFocus={(event) => {
                event.preventDefault();
                keep.current?.focus();
              }}
              onCloseAutoFocus={(event) => {
                if (feedbackRef.current) {
                  event.preventDefault();
                  feedbackRef.current.focus();
                } else if (committed.current) {
                  event.preventDefault();
                  focusSummary();
                }
              }}
              trigger={
                <Button
                  variant={action === 'confirm' ? 'primary' : 'secondary'}
                  disabled={!canAct || busy}
                >
                  {commands[action].label}
                </Button>
              }
            >
              {!busy && order.status !== 'reserved' ? (
                <Notice tone="warning">{terminalMessage[order.status]}</Notice>
              ) : (
                deadlinePassed &&
                command === action && (
                  <Notice tone="warning">
                    The reservation deadline has passed.
                  </Notice>
                )
              )}
              <div className={styles.dialogActions}>
                <DialogClose>
                  <Button ref={keep} disabled={busy}>
                    Keep order as is
                  </Button>
                </DialogClose>
                <Button
                  variant="primary"
                  disabled={!canAct || busy}
                  onClick={() => void execute(action)}
                >
                  {busy ? 'Saving…' : commands[action].label}
                </Button>
              </div>
            </Dialog>
          ))}
        </div>
      )}
    </>
  );
}
