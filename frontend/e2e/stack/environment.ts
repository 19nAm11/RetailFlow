import { spawn } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';
import { createServer } from 'vite';

type Store = { id: string; name: string };
export type Role = 'admin' | 'manager' | 'viewer' | 'associate';
function credentials() {
  return {
    password: randomBytes(32).toString('hex'),
    otpKey: randomBytes(16).toString('hex'),
  };
}
type Product = { id: string; sku: string; name: string };
export type Environment = {
  origin: string;
  api: string;
  issuer: string;
  clientId: string;
  audience: string;
  spki: string;
  admin: string;
  manager: string;
  associate: string;
  viewer: string;
  seed: { north: Store; south: Store; mug: Product; tea: Product };
};

const directory = fileURLToPath(
  new URL(
    '../../../TestResults/playwright-host/bin/RetailFlow.IntegrationTests/release/',
    import.meta.url,
  ),
);

async function frontend(env: Environment) {
  if (
    env.origin !== 'http://127.0.0.1:4176' ||
    !/^http:\/\/127\.0\.0\.1:\d+$/.test(env.api) ||
    !/^https:\/\/127\.0\.0\.1:\d+\/realms\/retailflow-e2e$/.test(env.issuer)
  ) {
    throw new Error('Refusing unexpected Playwright endpoints.');
  }
  return createServer({
    mode: 'stack-e2e',
    envPrefix: [],
    define: {
      'import.meta.env.VITE_OIDC_PROVIDER': JSON.stringify('keycloak'),
      'import.meta.env.VITE_OIDC_ISSUER': JSON.stringify(env.issuer),
      'import.meta.env.VITE_OIDC_CLIENT_ID': JSON.stringify(env.clientId),
      'import.meta.env.VITE_OIDC_AUDIENCE': JSON.stringify(env.audience),
      'import.meta.env.VITE_DEMO_MODE': JSON.stringify('false'),
      'import.meta.env.VITE_API_BASE_URL': JSON.stringify('/api/v1'),
    },
    server: {
      host: '127.0.0.1',
      port: 4176,
      strictPort: true,
      proxy: { '^/api/v1(?:[/?]|$)': { target: env.api, changeOrigin: true } },
    },
  });
}

export async function withEnvironment(
  run: (
    env: Environment,
    logins: Record<Role, ReturnType<typeof credentials>>,
  ) => Promise<void>,
) {
  if (
    process.env.RETAILFLOW_TEST_POSTGRES ||
    process.env.RETAILFLOW_TEST_RABBITMQ
  ) {
    throw new Error(
      'Clear RETAILFLOW_TEST_POSTGRES and RETAILFLOW_TEST_RABBITMQ before running isolated browser tests.',
    );
  }
  const child = spawn(
    'dotnet',
    ['RetailFlow.IntegrationTests.dll', '--playwright'],
    {
      cwd: directory,
      windowsHide: true,
      stdio: 'pipe',
    },
  );
  const logins = {
    admin: credentials(),
    manager: credentials(),
    associate: credentials(),
    viewer: credentials(),
  };
  const lines = createInterface({ input: child.stdout });
  // Only surface the exception type. Host logs can include request or provider data.
  let failure = '';
  child.stderr.setEncoding('utf8').on('data', (chunk: string) => {
    failure ||= chunk.match(/Unhandled exception\. ([\w.]+)/)?.[1] ?? '';
  });
  const ready = new Promise<string>((resolve, reject) => {
    child.on('error', reject);
    child.stdin.on('error', reject);
    child.once('close', () =>
      reject(
        new Error(
          'Disposable host did not start. Check Docker and test overrides. ' +
            failure,
        ),
      ),
    );
    const marker = 'PLAYWRIGHT_READY ';
    lines.on('line', (line) => {
      if (line.startsWith(marker)) resolve(line.slice(marker.length));
    });
    AbortSignal.timeout(210_000).addEventListener('abort', () =>
      reject(new Error('Disposable host startup timed out.')),
    );
  });
  const closed = new Promise<number | null>((resolve) =>
    child.once('close', resolve),
  );
  try {
    child.stdin.write(JSON.stringify(logins) + '\n');
    const env: Environment = JSON.parse(await ready);
    const server = await frontend(env);
    try {
      await server.listen();
      await run(env, logins);
    } finally {
      await server.close();
    }
  } finally {
    child.stdin.end();
    const deadline = setTimeout(() => child.kill(), 30_000);
    await closed;
    clearTimeout(deadline);
  }
  if (child.exitCode !== 0)
    throw new Error('Disposable host stopped unexpectedly. ' + failure);
}
