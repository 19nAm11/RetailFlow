import { useSyncExternalStore } from 'react';
import { isOnline, subscribeToConnection } from './connection';

export function useOnlineStatus() {
  return useSyncExternalStore(subscribeToConnection, isOnline, () => true);
}
