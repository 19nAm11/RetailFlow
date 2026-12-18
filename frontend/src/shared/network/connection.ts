export function isOnline() {
  return typeof navigator === 'undefined' || navigator.onLine !== false;
}

export function subscribeToConnection(listener: () => void) {
  window.addEventListener('online', listener);
  window.addEventListener('offline', listener);
  return () => {
    window.removeEventListener('online', listener);
    window.removeEventListener('offline', listener);
  };
}
