import { readFile } from 'node:fs/promises';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import react from '@vitejs/plugin-react';
import { loadEnv } from 'vite';
import { defineConfig } from 'vitest/config';
import { readApiBaseUrl } from './src/shared/config/environment.ts';
import { isPage } from './src/shared/auth/paths.ts';
import type { Connect, Plugin } from 'vite';

// Keep the SPA's accessible not-found screen and the HTTP status in sync.
function pageStatus(sample: boolean): Plugin {
  // Run after Vite's host checks, API proxy, static assets and SPA rewrite.
  function fallback(
    html: () => Promise<string>,
    allowSample: boolean,
  ): Connect.NextHandleFunction {
    return (req, res, next) => {
      const path = req.originalUrl?.split('?')[0];
      if (
        req.url !== '/index.html' ||
        !path ||
        path === '/index.html' ||
        isPage(path, allowSample)
      )
        return next();
      void html()
        .then((body) => {
          res.writeHead(404, {
            'Content-Type': 'text/html; charset=utf-8',
            'Cache-Control': 'no-store',
          });
          res.end(body);
        })
        .catch(next);
    };
  }
  return {
    name: 'retailflow-page-status',
    configureServer(server) {
      return () => {
        server.middlewares.use(
          fallback(
            async () =>
              server.transformIndexHtml(
                '/index.html',
                await readFile(root + 'index.html', 'utf8'),
              ),
            sample,
          ),
        );
      };
    },
    configurePreviewServer(server) {
      return () => {
        server.middlewares.use(
          fallback(() => readFile(root + 'dist/index.html', 'utf8'), false),
        );
      };
    },
  };
}

const root = fileURLToPath(new URL('.', import.meta.url));

export default defineConfig(({ command, mode }) => {
  const env = loadEnv(mode, root, [
    'VITE_DEMO_MODE',
    'VITE_API_BASE_URL',
    'DEV_',
  ]);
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
    plugins: [react(), pageStatus(env.VITE_DEMO_MODE === 'true')],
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
