import { ChevronDown } from 'lucide-react';
import { useId } from 'react';
import type { ComponentPropsWithRef, ReactNode } from 'react';
import styles from './primitives.module.css';

type ButtonProps = ComponentPropsWithRef<'button'> & {
  variant?: 'primary' | 'secondary' | 'ghost';
  size?: 'regular' | 'icon';
};

export function Button({
  variant = 'secondary',
  size = 'regular',
  type = 'button',
  className = '',
  ...props
}: ButtonProps) {
  return (
    <button
      {...props}
      type={type}
      data-variant={variant}
      data-size={size}
      className={`${styles.button} ${className}`}
    />
  );
}

type FieldProps = {
  label: string;
  hideLabel?: boolean;
  icon?: ReactNode;
  error?: string;
};

export function TextInput({
  label,
  hideLabel,
  icon,
  error,
  id,
  'aria-describedby': describedBy,
  ...props
}: FieldProps & ComponentPropsWithRef<'input'>) {
  const generatedId = useId();
  const inputId = id ?? generatedId;
  const errorId = `${inputId}-error`;
  return (
    <div className={styles.field}>
      <label htmlFor={inputId} className={hideLabel ? 'sr-only' : styles.label}>
        {label}
      </label>
      <div className={styles.control}>
        {icon && (
          <span className={styles.leading} aria-hidden="true">
            {icon}
          </span>
        )}
        <input
          {...props}
          id={inputId}
          data-leading={icon ? '' : undefined}
          aria-invalid={error ? true : props['aria-invalid']}
          aria-describedby={
            [describedBy, error && errorId].filter(Boolean).join(' ') ||
            undefined
          }
        />
      </div>
      {error && (
        <p id={errorId} className={styles.fieldError}>
          {error}
        </p>
      )}
    </div>
  );
}

export function SelectField({
  label,
  hideLabel,
  icon,
  error,
  children,
  id,
  'aria-describedby': describedBy,
  ...props
}: FieldProps & ComponentPropsWithRef<'select'>) {
  const generatedId = useId();
  const selectId = id ?? generatedId;
  const errorId = `${selectId}-error`;
  return (
    <div className={styles.field}>
      <label
        htmlFor={selectId}
        className={hideLabel ? 'sr-only' : styles.label}
      >
        {label}
      </label>
      <div className={styles.control}>
        {icon && (
          <span className={styles.leading} aria-hidden="true">
            {icon}
          </span>
        )}
        <select
          {...props}
          id={selectId}
          data-leading={icon ? '' : undefined}
          aria-invalid={error ? true : props['aria-invalid']}
          aria-describedby={
            [describedBy, error && errorId].filter(Boolean).join(' ') ||
            undefined
          }
        >
          {children}
        </select>
        <ChevronDown className={styles.trailing} aria-hidden="true" size={15} />
      </div>
      {error && (
        <p id={errorId} className={styles.fieldError}>
          {error}
        </p>
      )}
    </div>
  );
}

export function TextArea({
  label,
  error,
  id,
  'aria-describedby': describedBy,
  ...props
}: Pick<FieldProps, 'label' | 'error'> & ComponentPropsWithRef<'textarea'>) {
  const generatedId = useId();
  const inputId = id ?? generatedId;
  const errorId = `${inputId}-error`;
  return (
    <div className={styles.field}>
      <label htmlFor={inputId} className={styles.label}>
        {label}
      </label>
      <div className={styles.control}>
        <textarea
          {...props}
          id={inputId}
          aria-invalid={error ? true : props['aria-invalid']}
          aria-describedby={
            [describedBy, error && errorId].filter(Boolean).join(' ') ||
            undefined
          }
        />
      </div>
      {error && (
        <p id={errorId} className={styles.fieldError}>
          {error}
        </p>
      )}
    </div>
  );
}
