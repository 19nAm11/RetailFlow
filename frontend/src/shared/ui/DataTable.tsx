import { useEffect, useId, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import styles from './primitives.module.css';

export function DataTable({
  caption,
  children,
}: {
  caption: string;
  children: ReactNode;
}) {
  const scroll = useRef<HTMLDivElement>(null);
  const table = useRef<HTMLTableElement>(null);
  const hint = useId();
  const [overflow, setOverflow] = useState(false);

  useEffect(() => {
    const viewport = scroll.current;
    const content = table.current;
    if (!viewport || !content) return;
    const measure = () =>
      setOverflow(viewport.scrollWidth > viewport.clientWidth);
    measure();
    const observer = new ResizeObserver(measure);
    observer.observe(viewport);
    observer.observe(content);
    return () => observer.disconnect();
  }, []);

  return (
    <div className={styles.tableContainer}>
      {overflow && (
        <p id={hint} className={styles.tableHint}>
          Scroll horizontally to see more columns.
        </p>
      )}
      <div
        ref={scroll}
        className={styles.tableScroll}
        role="region"
        aria-label={`${caption} table`}
        aria-describedby={overflow ? hint : undefined}
        tabIndex={overflow ? 0 : undefined}
      >
        <table ref={table} className={styles.table}>
          <caption className="sr-only">{caption}</caption>
          {children}
        </table>
      </div>
    </div>
  );
}
