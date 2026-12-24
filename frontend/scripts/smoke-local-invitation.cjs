// Local only. Use a new disposable invite-* identity for each run.
const assert = require('node:assert/strict');
const { randomBytes } = require('node:crypto');
const { readFileSync } = require('node:fs');
const { resolve } = require('node:path');
const { chromium, expect } = require('@playwright/test');
const username = process.argv[2];
const site = 'https://localhost:5173';
const issuer = 'https://localhost:8443/realms/retailflow-dev';
const inbox = 'http://127.0.0.1:8025/api/v1/';
let step = 'read the local invitation';

async function readMail() {
  const login = readFileSync(
    resolve(process.env.LOCALAPPDATA, 'RetailFlow/local-auth/mailpit-auth'),
    'utf8',
  ).trim();
  async function get(path) {
    const response = await fetch(inbox + path, {
      redirect: 'error',
      headers: {
        Authorization: 'Basic ' + Buffer.from(login).toString('base64'),
      },
    });
    assert.equal(response.status, 200);
    return response.json();
  }
  const mail = (await get('messages')).messages.find((message) =>
    message.To.some((to) => to.Address === username + '@retailflow.invalid'),
  );
  const message = await get('message/' + encodeURIComponent(mail.ID));
  const url = new URL(
    message.Text.match(/https:\/\/localhost:8443\/[^\s]+/)[0],
  );
  assert.equal(
    url.origin + url.pathname,
    issuer + '/login-actions/action-token',
  );
  return url.href;
}

async function main() {
  assert.match(username, /^invite-[a-z0-9]{3,24}$/);
  const link = await readMail();
  let password = randomBytes(30).toString('base64url');
  const browser = await chromium.launch();
  try {
    const page = await browser.newPage();
    page.setDefaultTimeout(8000);
    step = 'open provider action';
    await page.goto(link);
    let profile = false,
      changed = false;
    for (let i = 0; i < 6; i++) {
      await page.waitForLoadState('domcontentloaded');
      assert.equal(new URL(page.url()).origin, new URL(issuer).origin);
      if (await page.locator('#password-new').count()) {
        step = 'set generated password at Keycloak';
        await page.locator('#password-new').fill(password);
        await page.locator('#password-confirm').fill(password);
        changed = true;
      } else if (await page.locator('#firstName').count()) {
        step = 'complete provider profile';
        await page.locator('#firstName').fill('Sam');
        await page.locator('#lastName').fill('Example');
        profile = true;
      } else if (await page.locator('#kc-info-message a').count()) {
        step = 'confirm email action';
        await Promise.all([
          page.waitForNavigation(),
          page.locator('#kc-info-message a').first().click(),
        ]);
        continue;
      } else break;
      await Promise.all([
        page.waitForNavigation(),
        page.locator('form [type="submit"]').first().click(),
      ]);
      if (profile && changed) break;
    }
    step = 'verify required actions';
    assert.ok(profile && changed);
    step = 'request a recovery email';
    await page.context().clearCookies();
    await page.goto(site + '/login');
    await page.getByText('Forgot your password?').click();
    await page.getByRole('button', { name: 'Open provider sign-in' }).click();
    await page.waitForURL(issuer + '/protocol/openid-connect/auth?*');
    await page.locator('a[href*="reset-credentials"]').click();
    await page.locator('#username').fill(username);
    await Promise.all([
      page.waitForNavigation(),
      page.locator('form [type="submit"]').first().click(),
    ]);
    step = 'complete password recovery';
    await expect.poll(async () => (await readMail()) !== link).toBe(true);
    await page.goto(await readMail());
    await page.locator('#password-new').waitFor();
    assert.equal(new URL(page.url()).origin, new URL(issuer).origin);
    password = randomBytes(30).toString('base64url');
    await page.locator('#password-new').fill(password);
    await page.locator('#password-confirm').fill(password);
    await Promise.all([
      page.waitForNavigation(),
      page.locator('form [type="submit"]').first().click(),
    ]);
    step = 'return to RetailFlow';
    await page.context().clearCookies();
    await page.goto(site + '/register');
    await page
      .getByRole('main')
      .getByRole('link', { name: 'Continue to sign in' })
      .click();
    await page.getByRole('button', { name: 'Continue to sign in' }).click();
    step = 'check provider recovery and sign in';
    await page.waitForURL(issuer + '/protocol/openid-connect/auth?*');
    await expect(page.locator('a[href*="reset-credentials"]')).toBeVisible();
    await page.locator('#username').fill(username);
    await page.locator('#password').fill(password);
    step = 'verify pending onboarding';
    const onboarding = page.waitForResponse(
      (response) =>
        new URL(response.url()).pathname === '/api/v1/users/onboarding',
    );
    await page.locator('#kc-login').click();
    const result = await onboarding;
    step = 'onboarding HTTP ' + result.status();
    assert.equal(result.status(), 200);
    assert.deepEqual(await result.json(), { status: 'pending' });
    await expect(
      page.getByRole('heading', { name: 'Welcome to RetailFlow' }),
    ).toBeVisible();
    step = 'confirm store access is forbidden';
    const authorization = await result.request().headerValue('authorization');
    assert.ok(authorization?.startsWith('Bearer '));
    const stores = await page.request.get(site + '/api/v1/stores', {
      headers: { authorization },
      maxRedirects: 0,
    });
    assert.equal(stores.status(), 403);
    step = 'confirm pending identities cannot inspect access administration';
    const users = await page.request.get(site + '/api/v1/admin/users', {
      headers: { authorization },
      maxRedirects: 0,
    });
    assert.equal(users.status(), 403);
    step = 'logout';
    await page.getByRole('button', { name: 'Sign out' }).click();
    await page.waitForURL(issuer + '/protocol/openid-connect/logout?*');
    await page.locator('#kc-logout').click();
    await expect(
      page.getByRole('heading', { name: 'Signed out' }),
    ).toBeVisible();
    console.log(
      'Invitation, profile, provider password recovery, verified pending session, stores and admin 403, and logout passed.',
    );
  } finally {
    await browser.close();
  }
}
main().catch(() => {
  console.error(
    'Local invitation failed at ' + step + '. Sensitive details omitted.',
  );
  process.exitCode = 1;
});
