import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import react from '@vitejs/plugin-react';
import { loadEnv } from 'vite';
import { defineConfig } from 'vitest/config';
import {
  readApiBaseUrl,
  readOidcConfig,
} from './src/shared/config/environment.ts';

const root = fileURLToPath(new URL('.', import.meta.url));

export default defineConfig(({ command, mode }) => {
  const env = loadEnv(mode, root, ['VITE_OIDC_', 'VITE_API_BASE_URL', 'DEV_']);
  readOidcConfig(env);
  const apiBase = readApiBaseUrl(env.VITE_API_BASE_URL);

  const certFile = env.DEV_TLS_CERT_FILE?.trim();
  const keyFile = env.DEV_TLS_KEY_FILE?.trim();
  const useDevServer = command === 'serve' && mode !== 'test';

  if (useDevServer && Boolean(certFile) !== Boolean(keyFile)) {
    throw new Error(
      'Set both DEV_TLS_CERT_FILE and DEV_TLS_KEY_FILE to enable HTTPS.',
    );
  }

  return {
    root,
    cacheDir: mode.endsWith('e2e') ? `node_modules/.vite-${mode}` : undefined,
    plugins: [react()],
    resolve: {
      alias: { '@': fileURLToPath(new URL('./src', import.meta.url)) },
    },
    server: {
      host: 'localhost',
      port: 5173,
      strictPort: true,
      https:
        useDevServer && certFile && keyFile
          ? { cert: readFileSync(certFile), key: readFileSync(keyFile) }
          : undefined,
      proxy: {
        [`^${apiBase}(?:[/?]|$)`]: {
          target: env.DEV_API_PROXY_TARGET?.trim() || 'http://127.0.0.1:5080',
          changeOrigin: true,
          rewrite: (path) => `/api/v1${path.slice(apiBase.length)}`,
        },
      },
    },
    test: {
      environment: 'node',
      include: ['src/**/*.test.{ts,tsx}'],
    },
  };
});
