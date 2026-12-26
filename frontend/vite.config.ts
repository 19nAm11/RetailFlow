import { readFile } from 'node:fs/promises';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import react from '@vitejs/plugin-react';
import { loadEnv } from 'vite';
import { defineConfig } from 'vitest/config';
import {
  readApiBaseUrl,
  readOidcConfig,
} from './src/shared/config/environment.ts';
import {
  connectionPolicy,
  devApiTarget,
  publicEnvironment,
} from './src/shared/config/browserSecurity.ts';
import { isPage } from './src/shared/auth/paths.ts';
import type { Connect, Plugin } from 'vite';
import { indexedPaths, pageMetadata } from './src/app/public/metadata.ts';

function siteOrigin(value?: string) {
  if (!value?.trim()) return '';
  const url = new URL(value);
  if (
    url.protocol !== 'https:' ||
    url.username ||
    url.password ||
    url.pathname !== '/' ||
    url.search ||
    url.hash
  ) {
    throw new Error('VITE_PUBLIC_SITE_URL must be a public HTTPS origin.');
  }
  return url.origin;
}

// Use only fixed route metadata. Never copy request paths, search strings or
// callback parameters into the document head.
function pageStatus(sample: boolean, origin: string, issuer?: string): Plugin {
  function render(html: string, path: string, missing: boolean) {
    const meta = pageMetadata(path, missing);
    const tags = [
      '<title>' + meta.title + '</title>',
      '<meta name="description" content="' + meta.description + '">',
      '<meta name="robots" content="' + meta.robots + '">',
      '<meta property="og:title" content="' + meta.title + '">',
      '<meta property="og:description" content="' + meta.description + '">',
    ];
    if (origin) {
      tags.push(
        '<meta name="site-origin" content="' + origin + '">',
        '<meta property="og:image" content="' + origin + '/retailflow.svg">',
      );
      if (meta.path)
        tags.push(
          '<meta property="og:url" content="' + origin + meta.path + '">',
        );
    }
    return html.replace('<title>RetailFlow</title>', tags.join('\n    '));
  }

  function documentName(path: string, missing: boolean) {
    if (missing) return '404.html';
    const { path: publicPath } = pageMetadata(path);
    return publicPath === '/'
      ? 'index.html'
      : publicPath
        ? publicPath.slice(1) + '.html'
        : 'private.html';
  }

  // Run after host checks, API proxy, static assets and SPA rewrite.
  function fallback(
    devHtml?: () => Promise<string>,
  ): Connect.NextHandleFunction {
    return (req, res, next) => {
      const path = req.originalUrl?.split('?')[0];
      // Vite can rewrite /FEATURES to /FEATURES.html on a case-insensitive
      // filesystem. Validate the original path even for these HTML rewrites.
      if (!req.url?.endsWith('.html') || !path) return next();
      const route = path === '/index.html' ? '/' : path;
      const missing = !isPage(route, !!devHtml && sample);
      const body = devHtml
        ? devHtml().then((html) => render(html, route, missing))
        : readFile(root + 'dist/' + documentName(route, missing), 'utf8');
      void body
        .then((html) => {
          res.writeHead(missing ? 404 : 200, {
            'Content-Type': 'text/html; charset=utf-8',
            'Cache-Control': 'no-store',
            'X-Content-Type-Options': 'nosniff',
            'Referrer-Policy': 'no-referrer',
            'X-Frame-Options': 'DENY',
            'Permissions-Policy': 'camera=(), microphone=(), geolocation=()',
            'Content-Security-Policy':
              "frame-ancestors 'none'; base-uri 'none'; object-src 'none'; form-action 'self'" +
              (devHtml ? '' : "; script-src 'self'"),
          });
          res.end(html);
        })
        .catch(next);
    };
  }
  return {
    name: 'retailflow-page-status',
    enforce: 'post',
    configureServer(server) {
      return () => {
        server.middlewares.use(
          fallback(async () =>
            server.transformIndexHtml(
              '/index.html',
              await readFile(root + 'index.html', 'utf8'),
            ),
          ),
        );
      };
    },
    configurePreviewServer(server) {
      return () => {
        server.middlewares.use(fallback());
      };
    },
    generateBundle(_, bundle) {
      const index = bundle['index.html'];
      if (index?.type !== 'asset' || typeof index.source !== 'string')
        throw new Error('Missing SPA entry document.');
      // The build knows the issuer origin. Keep the policy ahead of all resource tags.
      const html = index.source.replace(
        '<head>',
        `<head>\n    <meta http-equiv="Content-Security-Policy" content="${connectionPolicy(issuer)}">`,
      );
      for (const path of [...indexedPaths, '/app', '/404']) {
        const missing = path === '/404';
        const fileName = documentName(path, missing);
        const source = render(html, path, missing);
        if (path === '/') index.source = source;
        else this.emitFile({ type: 'asset', fileName, source });
      }
    },
  };
}

const root = fileURLToPath(new URL('.', import.meta.url));

export default defineConfig(({ command, mode }) => {
  const azureHosted = mode === 'azure-hosted';
  const env: Record<string, string | undefined> =
    mode === 'stack-e2e'
      ? {}
      : azureHosted || mode.endsWith('e2e')
        ? process.env
        : loadEnv(mode, root, ['VITE_', 'DEV_']);
  const apiBase = readApiBaseUrl(env.VITE_API_BASE_URL);
  const origin = siteOrigin(env.VITE_PUBLIC_SITE_URL);
  if (azureHosted) {
    const oidc = readOidcConfig(env);
    if (
      !origin ||
      apiBase !== '/api/v1' ||
      oidc?.provider !== 'auth0' ||
      env.VITE_DEMO_MODE === 'true'
    ) {
      throw new Error(
        'The Azure artifact requires its public HTTPS origin, /api/v1, an Auth0 SPA configuration, and sample mode off.',
      );
    }
  }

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
    envPrefix: [],
    define: publicEnvironment(env),
    envDir: azureHosted || mode.endsWith('e2e') ? false : root,
    cacheDir: mode.endsWith('e2e') ? `node_modules/.vite-${mode}` : undefined,
    plugins: [
      react(),
      pageStatus(env.VITE_DEMO_MODE === 'true', origin, env.VITE_OIDC_ISSUER),
    ],
    resolve: {
      alias: { '@': fileURLToPath(new URL('./src', import.meta.url)) },
    },
    server: {
      cors: false,
      host: 'localhost',
      port: 5173,
      strictPort: true,
      https:
        useDevServer && certFile && keyFile
          ? { cert: readFileSync(certFile), key: readFileSync(keyFile) }
          : undefined,
      // An unmatched test request must never reach a developer's live API.
      proxy: mode.endsWith('e2e')
        ? undefined
        : {
            [`^${apiBase}(?:[/?]|$)`]: {
              target: devApiTarget(env.DEV_API_PROXY_TARGET),
              changeOrigin: true,
              rewrite: (path) => `/api/v1${path.slice(apiBase.length)}`,
            },
          },
    },
    preview: { cors: false },
    test: {
      environment: 'node',
      include: ['src/**/*.test.{ts,tsx}'],
    },
  };
});
