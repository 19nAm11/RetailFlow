import { LosslessNumber } from 'lossless-json';

export type Decoder<T> = (value: unknown) => T;

function invalid(): never {
  throw new Error('Unexpected API response shape.');
}

export function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

export const text: Decoder<string> = (value) =>
  typeof value === 'string' ? value : invalid();

export const boolean: Decoder<boolean> = (value) =>
  typeof value === 'boolean' ? value : invalid();

export const integer: Decoder<number> = (value) => {
  if (!(value instanceof LosslessNumber) || !/^-?\d+$/.test(value.value))
    return invalid();
  const number = Number(value.value);
  return Number.isSafeInteger(number) ? number : invalid();
};

export const usd: Decoder<string> = (value) => {
  if (!(value instanceof LosslessNumber)) return invalid();
  const match = /^(\d+)(?:\.(\d{1,2})0*)?$/.exec(value.value);
  if (!match) return invalid();
  return `${match[1]}.${(match[2] ?? '').padEnd(2, '0')}`;
};

export const oneOf =
  <T extends string>(...choices: T[]): Decoder<T> =>
  (value) =>
    choices.find((choice) => choice === value) ?? invalid();

export const nullable =
  <T>(decode: Decoder<T>): Decoder<T | null> =>
  (value) =>
    value === null ? null : decode(value);

export const list =
  <T>(decode: Decoder<T>): Decoder<T[]> =>
  (value) =>
    Array.isArray(value) ? value.map(decode) : invalid();

export function object<T>(fields: {
  [K in keyof T]: Decoder<T[K]>;
}): Decoder<T> {
  return (value) => {
    if (!isRecord(value)) return invalid();
    // All keys in the mapped result are constructed by their corresponding decoder.
    return Object.fromEntries(
      (Object.keys(fields) as (keyof T & string)[]).map((key) => [
        key,
        fields[key](Object.hasOwn(value, key) ? value[key] : undefined),
      ]),
    ) as T;
  };
}
