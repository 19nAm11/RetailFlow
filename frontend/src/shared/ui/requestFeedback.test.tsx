// @vitest-environment jsdom
import { act } from 'react';
import { createRoot } from 'react-dom/client';
import type { Root } from 'react-dom/client';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ApiError } from '@/shared/api/errors';
import { ConnectionNotice, ReadError, RetryButton } from './requestFeedback';
import { ToastProvider } from './ToastProvider';
import { useToast } from './useToast';
import { TextArea } from './controls';

function Notify() {
  const notify = useToast();
  return (
    <button
      onClick={() => {
        notify({ text: 'Product saved.' });
        notify({ text: 'Review stock in this store.', tone: 'warning' });
      }}
    >
      Show notifications
    </button>
  );
}

describe('request feedback', () => {
  let target: HTMLDivElement;
  let root: Root;

  beforeEach(() => {
    vi.stubGlobal('IS_REACT_ACT_ENVIRONMENT', true);
    target = document.body.appendChild(document.createElement('div'));
    root = createRoot(target);
  });

  afterEach(async () => {
    await act(() => root.unmount());
    target.remove();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  it('announces offline status and enables a failed read again on reconnect', async () => {
    const online = vi.spyOn(navigator, 'onLine', 'get').mockReturnValue(false);
    const retry = vi.fn().mockResolvedValue(undefined);
    await act(() =>
      root.render(
        <>
          <ConnectionNotice />
          <ReadError
            error={new ApiError('offline', 'Transport message')}
            message="Could not read stores."
            onRetry={retry}
          />
        </>,
      ),
    );
    const button = target.querySelector('button')!;
    expect(target.querySelector('[role="status"]')?.textContent).toContain(
      'You’re offline',
    );
    expect(button.disabled).toBe(true);
    await act(() => button.click());
    expect(retry).not.toHaveBeenCalled();

    online.mockReturnValue(true);
    await act(() => {
      window.dispatchEvent(new Event('online'));
    });
    expect(target.querySelector('[role="status"]')?.textContent).toBe('');
    expect(target.querySelector('[role="alert"]')?.textContent).toContain(
      'The connection is back',
    );
    expect(button.disabled).toBe(false);
    await act(async () => {
      button.click();
      await retry.mock.results[0]?.value;
    });
    expect(retry).toHaveBeenCalledOnce();
    expect(button.disabled).toBe(false);
  });

  it('deduplicates a safe retry and reports an unexpected rejection without exposing it', async () => {
    let reject!: (error: Error) => void;
    const retry = vi.fn(
      () =>
        new Promise<void>((_, fail) => {
          reject = fail;
        }),
    );
    await act(() => root.render(<RetryButton onRetry={retry} />));
    const button = target.querySelector('button')!;

    await act(() => {
      button.click();
      button.click();
    });
    expect(retry).toHaveBeenCalledOnce();
    expect(button.disabled).toBe(true);
    await act(async () => {
      reject(new Error('Private API hostname'));
      await expect(retry.mock.results[0]?.value).rejects.toThrow(
        'Private API hostname',
      );
    });
    expect(button.disabled).toBe(false);
    expect(target.querySelector('[role="alert"]')?.textContent).toContain(
      'The retry couldn’t finish.',
    );
    expect(target.textContent).not.toContain('Private API hostname');
  });

  it('shows permission feedback without offering a retry or exposing raw details', async () => {
    await act(() =>
      root.render(
        <ReadError
          message="Could not read stores."
          error={
            new ApiError('http', 'Private account data', {
              status: 403,
              correlationId: 'private-identifier',
            })
          }
          onRetry={vi.fn()}
        />,
      ),
    );
    expect(target.querySelector('[role="alert"]')?.textContent).toContain(
      'permission',
    );
    expect(target.querySelector('button')).toBeNull();
    expect(target.textContent).not.toMatch(
      /Private account data|private-identifier/,
    );
  });

  it('announces multiple toasts and keeps warnings available until dismissed', async () => {
    vi.useFakeTimers();
    await act(() =>
      root.render(
        <ToastProvider>
          <Notify />
        </ToastProvider>,
      ),
    );
    await act(() => target.querySelector('button')!.click());
    const region = target.querySelector('[aria-label="Notifications"]')!;
    expect(region.getAttribute('aria-live')).toBe('polite');
    expect(region.textContent).toContain('Product saved.');
    expect(region.textContent).toContain('Review stock in this store.');

    await act(() => vi.advanceTimersByTime(6000));
    expect(region.textContent).not.toContain('Product saved.');
    const dismiss = region.querySelector<HTMLButtonElement>(
      '[aria-label="Dismiss notification: Review stock in this store."]',
    )!;
    await act(() => dismiss.click());
    expect(region.textContent).toBe('');
  });

  it('preserves focused notifications and returns focus when dismissed', async () => {
    vi.useFakeTimers();
    await act(() =>
      root.render(
        <ToastProvider>
          <Notify />
        </ToastProvider>,
      ),
    );
    const trigger = target.querySelector('button')!;
    await act(() => {
      trigger.focus();
      trigger.click();
    });
    const [success, warning] = Array.from(
      target.querySelectorAll<HTMLButtonElement>(
        '[aria-label^="Dismiss notification"]',
      ),
    );
    await act(() => success!.focus());
    await act(() => vi.advanceTimersByTime(12_000));
    expect(success!.isConnected).toBe(true);
    expect(document.activeElement).toBe(success);
    await act(() => success!.click());
    expect(document.activeElement).toBe(warning);
    await act(() => warning!.click());
    expect(document.activeElement).toBe(trigger);
  });

  it('retains textarea instructions and invalid state alongside its inline error', async () => {
    await act(() =>
      root.render(
        <>
          <p id="reason-help">Explain the correction.</p>
          <TextArea
            label="Reason"
            id="reason"
            aria-describedby="reason-help"
            error="Enter a reason."
          />
        </>,
      ),
    );
    const textarea = target.querySelector('textarea')!;
    expect(textarea.labels?.[0]?.textContent).toBe('Reason');
    expect(textarea.getAttribute('aria-invalid')).toBe('true');
    expect(textarea.getAttribute('aria-describedby')).toBe(
      'reason-help reason-error',
    );
  });
});
