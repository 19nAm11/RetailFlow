import { CircleAlert, CircleCheck, Info, TriangleAlert } from 'lucide-react';
import type { ReactNode } from 'react';
import styles from './primitives.module.css';

type Tone = 'neutral' | 'success' | 'warning' | 'danger' | 'info';
const noticeIcons = {
  neutral: Info,
  success: CircleCheck,
  warning: TriangleAlert,
  danger: CircleAlert,
  info: Info,
};

export function Badge({
  tone = 'neutral',
  children,
}: {
  tone?: Tone;
  children: ReactNode;
}) {
  return (
    <span className={styles.badge} data-tone={tone}>
      <span aria-hidden="true" />
      {children}
    </span>
  );
}

export function Notice({
  tone = 'info',
  children,
}: {
  tone?: Tone;
  children: ReactNode;
}) {
  const Icon = noticeIcons[tone];
  return (
    <div className={styles.notice} data-tone={tone}>
      <Icon aria-hidden="true" size={18} />
      <div>{children}</div>
    </div>
  );
}
