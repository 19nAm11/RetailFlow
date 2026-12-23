import { defineConfig } from '@playwright/test';

export default defineConfig({
  testDir: './e2e/stack',
  testMatch: '**/*.stack.ts',
  forbidOnly: !!process.env.CI,
  workers: 1, // One exact redirect origin registered with each disposable realm.
  timeout: 60_000,
  expect: { timeout: 12_000 },
  outputDir: 'test-results/stack',
  reporter: 'list',
  use: { trace: 'off', screenshot: 'off', video: 'off' },
});
