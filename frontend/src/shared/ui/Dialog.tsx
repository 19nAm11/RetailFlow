import * as Primitive from '@radix-ui/react-dialog';
import { X } from 'lucide-react';
import type { ReactElement, ReactNode } from 'react';
import { Button } from './controls';
import styles from './primitives.module.css';

export function Dialog({
  trigger,
  title,
  description,
  children,
  drawer = false,
  open,
  onOpenChange,
  onOpenAutoFocus,
  onCloseAutoFocus,
  closeDisabled = false,
}: {
  trigger: ReactElement;
  title: string;
  description?: string;
  children: ReactNode;
  drawer?: boolean;
  open?: boolean;
  onOpenChange?: (open: boolean) => void;
  onOpenAutoFocus?: (event: Event) => void;
  onCloseAutoFocus?: (event: Event) => void;
  closeDisabled?: boolean;
}) {
  return (
    <Primitive.Root open={open} onOpenChange={onOpenChange}>
      <Primitive.Trigger asChild>{trigger}</Primitive.Trigger>
      <Primitive.Portal>
        <Primitive.Overlay className={styles.overlay} />
        <Primitive.Content
          className={styles.dialog}
          data-drawer={drawer || undefined}
          onOpenAutoFocus={onOpenAutoFocus}
          onCloseAutoFocus={onCloseAutoFocus}
          {...(description ? {} : { 'aria-describedby': undefined })}
        >
          <Primitive.Title className={styles.dialogTitle}>
            {title}
          </Primitive.Title>
          {description && (
            <Primitive.Description className={styles.dialogDescription}>
              {description}
            </Primitive.Description>
          )}
          <Primitive.Close asChild>
            <Button
              variant="ghost"
              size="icon"
              className={styles.dialogClose}
              aria-label="Close dialog"
              disabled={closeDisabled}
            >
              <X size={20} aria-hidden="true" />
            </Button>
          </Primitive.Close>
          {children}
        </Primitive.Content>
      </Primitive.Portal>
    </Primitive.Root>
  );
}

export function DialogClose({ children }: { children: ReactElement }) {
  return <Primitive.Close asChild>{children}</Primitive.Close>;
}
