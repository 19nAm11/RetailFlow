import { X } from 'lucide-react';
import { useCallback, useEffect, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { Button } from './controls';
import { Notice } from './feedback';
import type { ToastMessage } from './useToast';
import { ToastContext } from './useToast';
import styles from './requestFeedback.module.css';

type Entry = ToastMessage & { id: number };

export function ToastProvider({ children }: { children: ReactNode }) {
  const [entries, setEntries] = useState<Entry[]>([]);
  const sequence = useRef(0);
  const timers = useRef(new Map<number, number>());
  const returnFocus = useRef<HTMLElement | null>(null);

  const pause = useCallback((id: number) => {
    window.clearTimeout(timers.current.get(id));
    timers.current.delete(id);
  }, []);

  const dismiss = useCallback(
    (id: number) => {
      pause(id);
      setEntries((current) => current.filter((entry) => entry.id !== id));
    },
    [pause],
  );

  const resume = useCallback(
    (id: number) => {
      pause(id);
      timers.current.set(
        id,
        window.setTimeout(() => dismiss(id), 6_000),
      );
    },
    [dismiss, pause],
  );

  const notify = useCallback(
    (message: ToastMessage) => {
      const id = ++sequence.current;
      setEntries((current) => [...current, { ...message, id }]);
      if (!message.tone || message.tone === 'success') {
        resume(id);
      }
    },
    [resume],
  );

  useEffect(() => {
    const pending = timers.current;
    return () => {
      for (const timer of pending.values()) window.clearTimeout(timer);
      pending.clear();
    };
  }, []);

  return (
    <ToastContext.Provider value={notify}>
      {children}
      <div
        className={styles.toasts}
        role="region"
        aria-label="Notifications"
        aria-live="polite"
        aria-relevant="additions text"
        onFocus={(event) => {
          if (
            event.relatedTarget instanceof HTMLElement &&
            !event.currentTarget.contains(event.relatedTarget)
          ) {
            returnFocus.current = event.relatedTarget;
          }
        }}
      >
        {entries.map(({ id, text, tone }) => (
          <div
            className={styles.toast}
            key={id}
            onFocus={() => pause(id)}
            onBlur={(event) => {
              if (
                (!tone || tone === 'success') &&
                !event.currentTarget.matches(':hover')
              )
                resume(id);
            }}
            onPointerEnter={() => pause(id)}
            onPointerLeave={(event) => {
              if (
                (!tone || tone === 'success') &&
                !event.currentTarget.contains(document.activeElement)
              )
                resume(id);
            }}
          >
            <Notice tone={tone ?? 'success'}>{text}</Notice>
            <Button
              size="icon"
              variant="ghost"
              aria-label={`Dismiss notification: ${text}`}
              onClick={(event) => {
                if (document.activeElement === event.currentTarget) {
                  const notice = event.currentTarget.parentElement;
                  const adjacent =
                    notice?.nextElementSibling ??
                    notice?.previousElementSibling;
                  const destination =
                    adjacent?.querySelector('button') ??
                    (returnFocus.current?.isConnected
                      ? returnFocus.current
                      : null);
                  destination?.focus();
                  if (document.activeElement === event.currentTarget) {
                    document.querySelector<HTMLElement>('main h1')?.focus();
                  }
                }
                dismiss(id);
              }}
            >
              <X size={16} aria-hidden="true" />
            </Button>
          </div>
        ))}
      </div>
    </ToastContext.Provider>
  );
}
