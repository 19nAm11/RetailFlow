import { defineConfig, devices } from '@playwright/test';

const baseURL = 'http://localhost:4174';
const authURL = 'http://localhost:4175';
const developmentHttp = {
  DEV_TLS_CERT_FILE: '',
  DEV_TLS_KEY_FILE: '',
  VITE_PUBLIC_SITE_URL: '',
  VITE_API_BASE_URL: '/api/v1',
};

export default defineConfig({
  testDir: './e2e',
  outputDir: 'test-results/browser',
  forbidOnly: !!process.env.CI,
  workers: process.env.CI ? 2 : undefined,
  use: { baseURL, trace: 'off', screenshot: 'off', video: 'off' },
  projects: [
    {
      name: 'chromium',
      testIgnore: [
        '**/auth.spec.ts',
        '**/stack/**',
        '**/azure-hosting.spec.ts',
      ],
      use: { ...devices['Desktop Chrome'] },
    },
    {
      name: 'chromium-auth',
      testMatch: '**/auth.spec.ts',
      use: { ...devices['Desktop Chrome'], baseURL: authURL },
    },
  ],
  webServer: [
    {
      command: 'npm run dev -- --mode e2e --port 4174',
      url: baseURL,
      reuseExistingServer: false,
      env: {
        ...developmentHttp,
        VITE_DEMO_MODE: 'true',
        VITE_OIDC_ISSUER: '',
        VITE_OIDC_CLIENT_ID: '',
        VITE_OIDC_AUDIENCE: '',
      },
    },
    {
      command: 'npm run dev -- --mode auth-e2e --port 4175',
      url: authURL,
      reuseExistingServer: false,
      env: {
        ...developmentHttp,
        VITE_DEMO_MODE: 'false',
        VITE_OIDC_PROVIDER: 'auth0',
        VITE_OIDC_ISSUER: 'https://identity.retailflow.test/',
        VITE_OIDC_CLIENT_ID: 'retailflow-browser-test',
        VITE_OIDC_AUDIENCE: 'retailflow-api-test',
      },
    },
  ],
});
