import { createHmac } from 'node:crypto';
import { test as base, expect, type Page } from '@playwright/test';
import { withEnvironment, type Environment, type Role } from './environment';

// RFC 6238, matching the disposable realm's 30-second SHA-256 credential.
function oneTimeCode(key: string) {
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(Math.floor(Date.now() / 30_000)));
  const digest = createHmac('sha256', key).update(counter).digest();
  const offset = digest.readUInt8(digest.length - 1) & 15;
  const value = digest.readUInt32BE(offset) & 0x7fffffff;
  return String(value % 1_000_000).padStart(6, '0');
}

type Workspace = {
  page: Page;
  seed: Environment['seed'];
  signIn: (role: Role, destination: string) => Promise<void>;
};

export const test = base.extend<{ workspace: Workspace }>({
  workspace: [
    async ({ playwright }, use) => {
      await withEnvironment(async (env, logins) => {
        const browser = await playwright.chromium.launch({
          args: ['--ignore-certificate-errors-spki-list=' + env.spki],
        });
        try {
          const page = await browser.newPage({
            baseURL: env.origin,
            serviceWorkers: 'block',
          });
          const allowed = [env.origin, new URL(env.issuer).origin];
          const unexpected: string[] = [];
          await page.context().route('**/*', (route) => {
            const origin = new URL(route.request().url()).origin;
            if (allowed.includes(origin)) return route.continue();
            unexpected.push(origin);
            return route.abort();
          });
          page.on('pageerror', (error) => unexpected.push(error.name));
          await use({
            page,
            seed: env.seed,
            async signIn(role, destination) {
              await page.goto(destination);
              await page
                .getByRole('button', { name: 'Continue to sign in' })
                .click();
              await page.waitForURL(
                (url) =>
                  url.origin + url.pathname ===
                  env.issuer + '/protocol/openid-connect/auth',
              );
              const params = new URL(page.url()).searchParams;
              expect(params.get('client_id')).toBe(env.clientId);
              expect(params.get('redirect_uri')).toBe(
                env.origin + '/auth/callback',
              );
              expect(params.get('code_challenge_method')).toBe('S256');
              for (const field of ['nonce', 'state', 'code_challenge'])
                expect(params.has(field)).toBe(true);
              await page.locator('#username').fill(env[role]);
              try {
                await page.locator('#password').fill(logins[role].password);
              } catch {
                // Playwright's fill diagnostics can contain the entered value.
                throw new Error('Could not fill the Keycloak password field.');
              }
              await page.locator('#kc-login').click();
              const otp = page.locator('#otp');
              await expect(otp).toBeVisible();
              try {
                await otp.fill(oneTimeCode(logins[role].otpKey));
              } catch {
                throw new Error('Could not fill the Keycloak one-time code.');
              }
              const account = page.waitForResponse(
                env.origin + '/api/v1/users/me',
              );
              await page.locator('#kc-login').click();
              const resolved = await account;
              expect(resolved.status()).toBe(200);
              const grants = await resolved.json();
              expect(grants.isAdmin).toBe(role === 'admin');
              if (role !== 'admin')
                expect(grants.memberships).toContainEqual(
                  expect.objectContaining({ storeId: env.seed.north.id, role }),
                );
              await expect(page).toHaveURL(env.origin + destination);
              await expect(
                page.getByRole('navigation', { name: 'Workspace' }),
              ).toBeVisible();
            },
          });
          expect(
            unexpected,
            'Unexpected external origins or browser errors',
          ).toEqual([]);
        } finally {
          await browser.close();
        }
      });
    },
    { timeout: 260_000 },
  ],
});

export async function signOut(page: Page) {
  await page.getByRole('button', { name: /^User menu for / }).click();
  await page.getByRole('menuitem', { name: 'Sign out' }).click();
  await page.getByRole('button', { name: 'Logout', exact: true }).click();
  await expect(
    page.getByRole('heading', { name: 'Signed out', exact: true }),
  ).toBeVisible();
  await page.goto('/app');
  await expect(
    page.getByRole('heading', { name: 'Sign in to RetailFlow' }),
  ).toBeVisible();
}

export function inventoryRow(page: Page, product: { name: string }) {
  return page
    .getByRole('table', { name: 'Inventory balances' })
    .getByRole('row')
    .filter({ hasText: product.name });
}

export function postResponse(page: Page, path: string) {
  return page.waitForResponse(
    (response) =>
      response.request().method() === 'POST' &&
      new URL(response.url()).pathname === '/api/v1' + path,
  );
}

export async function checkStock(
  page: Page,
  product: { name: string; sku: string },
  onHand: number,
  reserved: number,
  available: number,
) {
  await expect(inventoryRow(page, product).getByRole('cell')).toHaveText([
    product.sku,
    String(onHand),
    String(reserved),
    String(available),
    '0',
    'Above threshold',
  ]);
}
