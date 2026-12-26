import { expect, test } from '@playwright/test';

test('[azure] serves nested public documents and protected SPA entry points', async ({
  request,
  page,
}) => {
  const demo = await page.goto('/demo/inventory');
  expect(demo?.status()).toBe(200);
  await expect(page.getByRole('heading', { level: 1 })).toContainText(
    'Inventory',
  );

  for (const path of [
    '/app/inventory/movements',
    '/app/orders/new',
    '/app/orders/f7d83b4d-c7f9-4b29-846a-1e0a0d0316c3',
    '/app/stores/f7d83b4d-c7f9-4b29-846a-1e0a0d0316c3',
    '/auth/callback',
    '/signed-out',
  ]) {
    const response = await request.get(path);
    expect(response.status(), path).toBe(200);
    expect(response.headers()['cache-control']).toBe('no-store');
    expect(response.headers()['x-robots-tag']).toBe('noindex');
    expect(await response.text()).toContain('content="noindex, nofollow"');
  }
  await page.goto('/app/orders/new');
  await expect(
    page.getByRole('heading', { name: 'Sign in to RetailFlow' }),
  ).toBeVisible();
  await expect(page).toHaveURL(/\/login\?returnTo=%2Fapp%2Forders%2Fnew$/);
});

test('[azure] leaves missing routes and assets outside the SPA fallback', async ({
  request,
}) => {
  for (const path of [
    '/app/unknown',
    '/demo/unknown',
    '/assets/retailflow-missing.js',
    '/sample',
  ]) {
    const response = await request.get(path);
    expect(response.status(), path).toBe(404);
  }
});
