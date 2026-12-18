import { ReadError } from '@/shared/ui/requestFeedback';
import styles from './stores.module.css';

export function StoreReadError({
  error,
  retry,
}: {
  error: unknown;
  retry: () => void | Promise<unknown>;
}) {
  return (
    <div className={styles.state}>
      <ReadError
        error={error}
        message="Couldn’t load store information."
        onRetry={retry}
        deniedMessage="You don’t have permission to view this store or directory."
        missingMessage="This store could not be found."
      />
    </div>
  );
}
