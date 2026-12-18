import { createContext, useContext } from 'react';

export type ToastMessage = {
  text: string;
  tone?: 'success' | 'info' | 'warning';
};
export const ToastContext = createContext<(message: ToastMessage) => void>(
  () => {},
);

export function useToast() {
  return useContext(ToastContext);
}
