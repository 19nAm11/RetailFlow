import { FormError } from '@/shared/ui/requestFeedback';
import { Pencil, Plus } from 'lucide-react';
import { useEffect, useId, useRef, useState } from 'react';
import type { CreateStoreRequest, Store } from '@/shared/api/client';
import { sessionApi, useSession } from '@/shared/auth/session';
import { Button, TextInput } from '@/shared/ui/controls';
import { Dialog, DialogClose } from '@/shared/ui/Dialog';
import { useToast } from '@/shared/ui/useToast';
import { useStoreWrite } from './storeQueries';
import {
  storeChanges,
  storeWriteIssues,
  validateStore,
} from './storeValidation';
import type { StoreField, StoreIssues } from './storeValidation';
import styles from './stores.module.css';

export function StoreEditor({
  store,
  onSaved,
}: {
  store?: Store;
  onSaved?: (saved: Store) => void;
}) {
  const session = useSession();
  const toast = useToast();
  const [open, setOpen] = useState(false);
  const [issues, setIssues] = useState<StoreIssues>();
  const formRef = useRef<HTMLFormElement>(null);
  const summary = useRef<HTMLDivElement>(null);
  const needsFocus = useRef(false);
  const hintId = useId();

  function report(next: StoreIssues) {
    needsFocus.current = true;
    setIssues(next);
  }

  const write = useStoreWrite(
    async (values: CreateStoreRequest) => {
      if (!store) return sessionApi.createStore(values);
      return sessionApi.updateStore(store.id, storeChanges(store, values));
    },
    (saved) => {
      setOpen(false);
      toast({ text: store ? 'Store updated.' : 'Store created.' });
      onSaved?.(saved);
    },
  );

  useEffect(() => {
    if (!needsFocus.current || write.isPending) return;
    const invalid = formRef.current?.querySelector<HTMLInputElement>(
      '[aria-invalid="true"]',
    );
    (invalid ?? summary.current)?.focus();
    needsFocus.current = false;
  }, [issues, write.isPending]);

  function field(name: StoreField) {
    return {
      name,
      error: issues?.fields[name],
      onChange: () =>
        setIssues((current) => {
          if (!current?.fields[name]) return current;
          const fields = { ...current.fields };
          delete fields[name];
          return { fields, summary: current.summary };
        }),
    };
  }

  if (session.kind !== 'authenticated' || !session.account.isAdmin) return null;
  const hasIssues = Boolean(
    issues?.summary || Object.keys(issues?.fields ?? {}).length,
  );

  return (
    <Dialog
      open={open}
      onOpenChange={(next) => {
        if (write.isPending) return;
        if (next) {
          write.reset();
          setIssues(undefined);
        }
        setOpen(next);
      }}
      closeDisabled={write.isPending}
      onOpenAutoFocus={(event) => {
        const input = formRef.current?.querySelector('input');
        if (input) {
          event.preventDefault();
          input.focus();
        }
      }}
      title={store ? 'Edit store' : 'Add store'}
      description={
        store
          ? 'Update the name and location details for this store.'
          : 'Create a store with a unique code and location.'
      }
      trigger={
        store ? (
          <Button>
            <Pencil size={16} aria-hidden="true" /> Edit store
          </Button>
        ) : (
          <Button variant="primary">
            <Plus size={18} aria-hidden="true" /> Add store
          </Button>
        )
      }
    >
      <form
        ref={formRef}
        noValidate
        aria-busy={write.isPending}
        className={styles.editor}
        onSubmit={(event) => {
          event.preventDefault();
          if (write.isPending) return;
          const form = new FormData(event.currentTarget);
          const value = (name: StoreField) => String(form.get(name) ?? '');
          const result = validateStore(
            {
              code: store?.code ?? value('code'),
              name: value('name'),
              city: value('city'),
              region: value('region'),
              countryCode: value('countryCode'),
            },
            Boolean(store),
          );
          if ('issues' in result) {
            report(result.issues);
            return;
          }
          if (
            store &&
            Object.keys(storeChanges(store, result.values)).length === 0
          ) {
            setOpen(false);
          } else {
            setIssues(undefined);
            write.mutate(result.values, {
              onError: (error) =>
                report(storeWriteIssues(error, Boolean(store))),
            });
          }
        }}
      >
        {hasIssues && (
          <FormError ref={summary}>
            {issues?.summary ?? 'Check the highlighted fields and try again.'}
          </FormError>
        )}
        <fieldset className={styles.fields} disabled={write.isPending}>
          {!store && (
            <div>
              <TextInput
                label="Store code"
                required
                autoCapitalize="characters"
                spellCheck={false}
                aria-describedby={hintId}
                {...field('code')}
              />
              <p className={styles.fieldHint} id={hintId}>
                Start with a letter or digit. Hyphens and underscores are
                allowed.
              </p>
            </div>
          )}
          <TextInput
            label="Store name"
            required
            defaultValue={store?.name}
            {...field('name')}
          />
          <TextInput
            label="City"
            required
            defaultValue={store?.city}
            {...field('city')}
          />
          <TextInput
            label="Region (optional)"
            defaultValue={store?.region ?? ''}
            {...field('region')}
          />
          <TextInput
            label="Country code"
            required
            placeholder="US"
            autoCapitalize="characters"
            spellCheck={false}
            defaultValue={store?.countryCode}
            {...field('countryCode')}
          />
        </fieldset>
        <div className={styles.actions}>
          <DialogClose>
            <Button disabled={write.isPending}>Cancel</Button>
          </DialogClose>
          <Button variant="primary" type="submit" disabled={write.isPending}>
            {write.isPending ? 'Saving…' : 'Save store'}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}

export function StoreStatusAction({ store }: { store: Store }) {
  const session = useSession();
  const toast = useToast();
  const [open, setOpen] = useState(false);
  const cancel = useRef<HTMLButtonElement>(null);
  const summary = useRef<HTMLDivElement>(null);
  const action = store.isActive ? 'Deactivate' : 'Reactivate';
  const write = useStoreWrite(
    (isActive: boolean) => sessionApi.updateStore(store.id, { isActive }),
    (saved) => {
      setOpen(false);
      toast({
        text: saved.isActive ? 'Store reactivated.' : 'Store deactivated.',
      });
    },
  );
  useEffect(() => {
    if (write.isError) summary.current?.focus();
  }, [write.isError]);

  if (session.kind !== 'authenticated' || !session.account.isAdmin) return null;
  return (
    <Dialog
      open={open}
      onOpenChange={(next) => {
        if (write.isPending) return;
        if (next) write.reset();
        setOpen(next);
      }}
      closeDisabled={write.isPending}
      onOpenAutoFocus={(event) => {
        event.preventDefault();
        cancel.current?.focus();
      }}
      title={`${action} store`}
      description={
        store.isActive
          ? `Deactivating ${store.name} suspends staff access and prevents new reservations. Existing stock holds remain until released.`
          : `Reactivating ${store.name} restores access for staff with current assignments.`
      }
      trigger={<Button>{action} store</Button>}
    >
      {write.isError && (
        <FormError ref={summary}>
          {storeWriteIssues(write.error, true).summary ??
            'Couldn’t change the store status.'}
        </FormError>
      )}
      <div className={styles.actions}>
        <DialogClose>
          <Button ref={cancel} disabled={write.isPending}>
            Cancel
          </Button>
        </DialogClose>
        <Button
          variant="primary"
          disabled={write.isPending}
          onClick={() => write.mutate(!store.isActive)}
        >
          {write.isPending ? 'Saving…' : `${action} store`}
        </Button>
      </div>
    </Dialog>
  );
}
