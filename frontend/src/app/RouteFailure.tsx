import { useEffect, useRef } from 'react';
import { Button } from '@/shared/ui/controls';
import styles from './auth.module.css';

export function RouteFailure() {
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    heading.current?.focus();
  }, []);
  return (
    <main className={styles.page}>
      <section className={styles.card} aria-labelledby="unexpected-error">
        <h1 id="unexpected-error" ref={heading} tabIndex={-1}>
          This page couldn’t load
        </h1>
        <p>
          Try reloading the page. If the problem continues, contact your
          administrator.
        </p>
        <div className={styles.actions}>
          <Button onClick={() => window.location.reload()}>Reload page</Button>
        </div>
      </section>
    </main>
  );
}
