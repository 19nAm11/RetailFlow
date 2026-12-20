import { readFileSync } from 'node:fs';
import { expect, it } from 'vitest';

const realm = JSON.parse(
  readFileSync('../config/keycloak/retailflow-dev-realm.json', 'utf8'),
);
const [client] = realm.clients;

it('keeps invitations administrator controlled and recovery confined to local mail', () => {
  expect(realm).toMatchObject({
    registrationAllowed: false,
    resetPasswordAllowed: true,
    duplicateEmailsAllowed: false,
    bruteForceProtected: true,
    editUsernameAllowed: false,
    sslRequired: 'all',
    smtpServer: { host: 'mailpit', port: '1025' },
    groups: [{ name: 'retailflow-invited' }],
  });
  expect(realm.actionTokenGeneratedByAdminLifespan).toBe(1800);
  expect(realm.actionTokenGeneratedByUserLifespan).toBe(600);
  expect(realm.defaultGroups ?? []).toEqual([]);
  for (const user of realm.users) {
    expect(user.groups ?? []).toEqual([]);
    expect(user.credentials ?? []).toEqual([]);
  }
});

it('uses the dedicated PKCE client with exact destinations and an access-token invitation claim', () => {
  expect(client).toMatchObject({
    clientId: 'retailflow-web-local',
    publicClient: true,
    standardFlowEnabled: true,
    implicitFlowEnabled: false,
    directAccessGrantsEnabled: false,
    serviceAccountsEnabled: false,
    attributes: {
      'pkce.code.challenge.method': 'S256',
      'post.logout.redirect.uris': 'https://localhost:5173/signed-out',
    },
  });
  expect(client.secret).toBeUndefined();
  expect(client.redirectUris).toEqual(['https://localhost:5173/auth/callback']);
  expect(client.webOrigins).toEqual(['https://localhost:5173']);
  expect(client.defaultClientScopes).toEqual(
    expect.arrayContaining(['basic', 'profile', 'email']),
  );
  expect(client.protocolMappers).toContainEqual(
    expect.objectContaining({
      protocolMapper: 'oidc-group-membership-mapper',
      config: expect.objectContaining({
        'full.path': 'true',
        'claim.name': 'retailflow_groups',
        'access.token.claim': 'true',
        'id.token.claim': 'false',
        'userinfo.token.claim': 'false',
      }),
    }),
  );
});
