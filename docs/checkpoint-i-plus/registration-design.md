# Controlled registration and onboarding

## Decision

Choose administrator invitations for this single RetailFlow installation. The local provider is Keycloak 26.8.2 in [Compose](../../compose.local-auth.yaml). The SPA also supports Auth0. Its hosted tenant is a documented option, not a verified deployment. Public self-registration was off, no mail transport or invitation flow was configured and the API allowed only MFA-authorized administrators to pre-provision accounts. The existing identity key is the exact, case-sensitive issuer and subject pair. Store memberships grant viewer, associate or manager permissions independently of global administration.

| Option | Fit and risk |
| --- | --- |
| A. Provider invitation | Selected. An identity administrator controls eligibility. Keycloak hosts the credential and profile screens. A separate RetailFlow grant controls access. |
| B. Public signup followed by review | Would admit unsolicited identities to the provider and increase spam, recovery and review load. Keep closed. |
| C. Self-service organization creation | Would require a tenancy boundary and authority to create an owner. Outside the single-installation model. |

A provider invitation is a time-limited Keycloak required-action email for an administrator-created identity. It is not a RetailFlow bearer link. Nobody can request invitations or choose permissions through a public endpoint. Existing pre-provisioned users keep their current access rules.

## Trust boundary

The SPA still uses the authorization-code flow with S256 PKCE. Identity, profile completion, email verification and password recovery belong to the provider. An API access token must pass the existing signature, issuer, audience, lifetime, subject and issue-time checks. Neither email nor username links accounts. The invitation group permits creation of an unprivileged pending record only. The API ignores provider role claims for business access.

The ordinary account read stays side-effect free. A foreground sign-in with no permitted profile can try a bodyless onboarding request. Provisioning defaults off. An explicit client ID, matching authorized party, administrator-controlled invitation group, verified email and completed provider profile are required. Disabled users cannot reactivate themselves. A database uniqueness constraint and one atomic save protect concurrent first login. The first administrator-approved store grant removes the pending marker in the same transaction. Revocation does not restore it.

See [Keycloak administration](https://www.keycloak.org/docs/latest/server_admin/index.html) and the [Keycloak action email API](https://www.keycloak.org/docs-api/latest/rest-api/index.html) for provider-hosted setup and recovery.

## Enrollment lifecycle

1. An identity administrator verifies the request outside RetailFlow and invites one person. The public `/register` page describes these steps without making provider or API calls.
2. The recipient follows the provider email and completes verification, profile and password actions. They return to `/register` and select **Continue to sign in**. No invitation token passes through the SPA. The provider handles expired links. Have the administrator verify the identity before resending.
3. After the normal PKCE callback the browser calls `GET /api/v1/users/me`. An approved profile goes to the safe requested workspace destination, defaulting to `/app`. A non-admin without an active membership sees **No store access**. An Admin without the required MFA receives only effective staff permissions, if any.
4. On a foreground account denial (403), the client makes one authenticated `POST /api/v1/users/onboarding`. There is no body, query, role or target identity. No enrollment occurs on background refresh, unauthorized responses (401), network failure or anonymous navigation. A 403 from onboarding gives a generic denial. A 429 advises waiting. The browser never automatically retries the write.
5. For the opted-in issuer, require an access token with `typ=Bearer`, matching `azp`, and the exact group path `/retailflow-invited` in `retailflow_groups`. Missing email or missing boolean `email_verified=true` returns `verifyEmail`. Missing given or family name returns `completeProfile`. Neither creates a user. Use provider account settings and sign in again to obtain fresh claims. Disabled accounts are denied.
6. A complete invitation creates a non-admin user, a `pending_user_access` marker and a `user.accept-invite` audit entry together. A race on `uq_users_identity` reads the winning record. A pending user sees **Welcome to RetailFlow** and cannot read the profile, access stores or grant roles. The pending response carries no business data.
7. An MFA-authorized RetailFlow administrator lists `GET /api/v1/admin/users` and looks for `pendingApproval: true`. Inspect `GET /api/v1/admin/users/{userId}` and compare the issuer and subject with the approved provider identity. Verify the invitation is still authorized. Grant the least necessary role at an active store with `PUT /api/v1/admin/users/{userId}/store-memberships/{storeId}`, e.g. `{"role":"viewer"}`. This is an existing administrative API operation. There is no approval UI. The serialized transaction records `user.approve` and the membership change. Select **Check access** or sign in again. Settings shows effective grants and provider verification status. A subsequent revocation leaves an approved account without that assignment.

## Development and manual configuration

Follow [local sign-in and invitations](../local-sign-in.md). The [realm template](../../config/keycloak/retailflow-dev-realm.json) imports on first start. Setup reconciles the local mail, action lifetimes, group, mapper and email scope for existing development volumes. Keep the ignored bootstrap and mailbox files private. The [Mailpit inbox](https://mailpit.axllent.org/docs/configuration/http/) uses authentication on loopback. Its SMTP listener is internal to Compose. Anyone with mailbox access can recover development accounts. Never use this setup for real people or hosted systems.

For a separately managed Keycloak realm, follow these steps.

1. Configure the [exact SPA callback, logout URL, origin, API audience and MFA flow](../oidc-authentication.md). Use HTTPS, public code flow with S256, no wildcards, no client secret, and no implicit, password or service account grants on the SPA. Keep management credentials out of the application. Set up a trusted authenticated TLS SMTP provider for real delivery.
2. Keep public registration, duplicate emails and username edits off. Enable brute-force detection and Forgot password. Limit administrator action links to 30 minutes and user action links to 10 minutes. Enforce email verification for new users. Existing development fixtures have fictional unverified addresses and remain pre-provisioned. No migration marks them verified.
3. Add the built-in basic, profile and email scopes by default. Create a top-level `retailflow-invited` group with no permissions, no self-service enrollment and no default membership. Use the dedicated client Group Membership mapper from the template with full paths and the access token only. Never map editable user attributes to invitation or assurance claims.
4. Apply `20261220041740_AddPendingUserAccess` before deploying the new API. Upgrade every API replica before setting `Authentication__InvitationClientId` to the exact SPA client ID. Unset disables acceptance. Auth0 stays on administrative provisioning unless independently configured and verified. Avoid mixed versions. Older APIs do not recognize pending records. The migration refuses downgrade with outstanding approvals. Preserve records and disable unapproved accounts before any operator-reviewed rollback.
5. In the Keycloak Admin Console create a unique enabled user with the intended unverified email, add the invitation group and require Verify Email, Update Profile and Update Password. Send an actions email from the credentials screen or use the administrator-only `PUT /admin/realms/{realm}/users/{id}/execute-actions-email?lifespan=1800` with `["VERIFY_EMAIL","UPDATE_PROFILE","UPDATE_PASSWORD"]`. Omit the redirect URI. Never distribute an initial password. For recovery select **Forgot your password?** on `/login`, then use the provider reset screen.

## Operational limits

- The 20-attempt per-minute onboarding limit is per validated subject and API process. For a hosted deployment also limit requests and mail delivery at the provider and edge. Monitor denied requests and audit changes without logging tokens, action links or email bodies.
- A link expiry limits the email action. It does not automatically remove group eligibility. Withdraw an invitation by removing the group and disabling the provider identity. Invalidate outstanding sessions and credentials, and disable the local account if created. A signed access token can remain usable until expiry or API revocation. Removing a group alone does not revoke existing RetailFlow grants. Verification is a first-login check. Later profile changes do not relink an account.
- Approval is an explicit human decision. The new user cannot apply grants to themselves. No organization, owner or automatic global administrator is created. Profile and password edits stay at Keycloak. The account console opens in another tab with no tokens in its URL.

## Verification

The real local Chromium checks cover an invitation delivered to Mailpit, provider profile completion, password reset by email, PKCE, pending access, a denied store request and logout. A separate existing manager login exercises actual workspace screens and cross-store denials. PostgreSQL integration tests exercise the MFA approval transition, concurrency, disabled accounts, rejection of role and store injection, revocation, schema upgrades and downgrade safety. Browser fixtures cover the transition from pending to approved and missing profile, email and store states. No hosted tenant, external email delivery or live administrator grant is required by these checks.
