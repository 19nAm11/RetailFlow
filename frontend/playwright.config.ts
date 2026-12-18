import { defineConfig, devices } from '@playwright/test';

const baseURL = 'http://localhost:4174';
const authURL = 'http://localhost:4175';
const developmentHttp = { DEV_TLS_CERT_FILE: '', DEV_TLS_KEY_FILE: '' };

export default defineConfig({
  testDir: './e2e',
  use: { baseURL, trace: 'retain-on-failure' },
  projects: [
    {
      name: 'chromium',
      testIgnore: '**/auth.spec.ts',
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
        VITE_API_BASE_URL: '/api/v1',
        VITE_OIDC_PROVIDER: 'auth0',
        VITE_OIDC_ISSUER: 'https://identity.retailflow.test/',
        VITE_OIDC_CLIENT_ID: 'retailflow-browser-test',
        VITE_OIDC_AUDIENCE: 'retailflow-api-test',
      },
    },
  ],
});
