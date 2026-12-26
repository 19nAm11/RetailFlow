import { defineConfig, devices } from '@playwright/test';

const baseURL = 'https://localhost:4175';
const { RETAILFLOW_SWA_CERT: certificate, RETAILFLOW_SWA_KEY: key } =
  process.env;
if (!certificate || !key) throw new Error('Use npm run test:e2e:azure.');

export default defineConfig({
  testDir: './e2e',
  testMatch: [
    '**/auth.spec.ts',
    '**/azure-hosting.spec.ts',
    '**/public.spec.ts',
  ],
  grep: /\[azure\]|anonymous routes have no business or identity traffic|uses PKCE, restores a protected link|ends the session on expiry|blocks the workspace when the API returns|rejects an unsolicited callback/,
  outputDir: 'test-results/azure-browser',
  forbidOnly: !!process.env.CI,
  workers: 2,
  use: {
    ...devices['Desktop Chrome'],
    baseURL,
    ignoreHTTPSErrors: true,
    trace: 'off',
    screenshot: 'off',
    video: 'off',
  },
  webServer: {
    command:
      'npm exec --yes --package @azure/static-web-apps-cli@2.1.0 -- swa start ./test-results/azure-site --swa-config-location ./test-results/azure-site --host localhost --port 4175 --ssl' +
      ` --ssl-cert ${JSON.stringify(certificate)} --ssl-key ${JSON.stringify(key)}`,
    url: baseURL,
    ignoreHTTPSErrors: true,
    reuseExistingServer: false,
    timeout: 120_000,
  },
});
