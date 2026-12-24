# RetailFlow OIDC authentication

Use [Keycloak](https://www.keycloak.org/) on the developer workstation and [Auth0](https://auth0.com/) for the hosted demo. Treat each environment as a separate identity boundary with its own issuer, client registration, audience, and RetailFlow users. The React SPA is a public OpenID Connect client. ASP.NET Core is the OAuth resource server. PostgreSQL is the source of truth for account status and application grants.

The SPA signs in through the configured provider and checks the API’s self-profile endpoint before opening the workspace. The API validates bearer tokens and resolves current account and store grants from PostgreSQL.

## Environment settings

Replace `retailflow-demo.example.com` with the deployed UI hostname and `<auth0-tenant-domain>` with the exact Auth0 domain assigned to the demo tenant. Use that same tenant domain for browser login, discovery, and API validation. Copy the discovery document's `issuer` value verbatim, including Auth0's trailing slash.

| Setting | Local development | Deployed demo |
| --- | --- | --- |
| Identity provider | Keycloak realm `retailflow-dev` | Dedicated Auth0 demo tenant with Universal Login |
| SPA `VITE_OIDC_PROVIDER` | `keycloak` | `auth0` |
| API `Authentication__Authority` and SPA `VITE_OIDC_ISSUER` | `https://localhost:8443/realms/retailflow-dev` | `https://<auth0-tenant-domain>/` |
| Discovery path on the issuer URL | `/.well-known/openid-configuration` | `/.well-known/openid-configuration` |
| API `Authentication__Audience` and SPA `VITE_OIDC_AUDIENCE` | `retailflow-api-local` | `https://retailflow-demo.example.com/api` |
| Admin MFA setting | `Authentication__AdminMfaAcr=urn:retailflow:acr:mfa` | `Authentication__AdminMfaTimestampClaim=https://retailflow-demo.example.com/claims/mfa_at` |
| SPA `VITE_OIDC_CLIENT_ID` | `retailflow-web-local` | Auth0-generated Client ID for the `RetailFlow Demo Web` SPA |
| SPA origin and allowed web origin | `https://localhost:5173` | `https://retailflow-demo.example.com` |
| Exact allowed login callback | `https://localhost:5173/auth/callback` | `https://retailflow-demo.example.com/auth/callback` |
| Exact allowed post-logout redirect | `https://localhost:5173/signed-out` | `https://retailflow-demo.example.com/signed-out` |
| API route as seen by the SPA | `/api/v1` via the Vite proxy to `http://127.0.0.1:5080` | `/api/v1` on the SPA's HTTPS origin via ingress routing |
| API `DOTNET_ENVIRONMENT` | `Development` | `Production` |

The Vite keys are public build settings. Use a fixed HTTPS local port with a trusted certificate for `localhost` and set the Vite TLS certificate and key paths. Serve `/auth/callback` and `/signed-out` through the SPA, including on direct navigation. Keep the API loopback-only locally and route the deployed UI and API through the same public origin. Set the API keys in [local configuration](local-configuration.md) or in the deployment environment. Keep infrastructure credentials in User Secrets or deployment secret references.

## Browser sign-in and API validation

1. RetailFlow uses `oidc-client-ts` for both providers. The browser requests Authorization Code with PKCE `S256`, state, nonce, and the `openid profile` scopes. Auth0 receives the API identifier as `audience`. Keycloak supplies it from an access-token audience mapper. Configure interactive sign-in and short-lived access tokens of five minutes. Leave implicit, password, machine-to-machine, and offline access grants off for the SPA. The app keeps tokens in memory and starts a new authorization round trip after expiry or reload. [OAuth Security BCP](https://www.rfc-editor.org/rfc/rfc9700.html) · [Auth0 token storage](https://auth0.com/docs/secure/security-guidance/data-security/token-storage) · [Keycloak token storage](https://www.keycloak.org/securing-apps/javascript-adapter)
2. Send the access token in `Authorization: Bearer <access-token>`. ASP.NET Core `JwtBearer` uses HTTPS discovery and signing keys from the configured authority. The token and discovery document must both name that exact issuer. The API requires the configured resource audience, a valid RS256 signature, expiration, a valid lifetime within 30 seconds of clock skew, and nonempty `sub` and valid `iat` claims. It preserves the original claims for the exact `(iss, sub)` lookup. The SPA client ID is the ID-token audience. The SPA removes callback parameters from the address bar before exchanging the code. Keep tokens out of persistent storage, logs, and URLs. [ASP.NET Core JWT bearer authentication](https://learn.microsoft.com/aspnet/core/security/authentication/configure-jwt-bearer-authentication?view=aspnetcore-10.0) · [OIDC authorization-code validation](https://openid.net/specs/openid-connect-core-1_0.html#IDTokenValidation)
3. After validation and credential revocation checks, pass the verified identity and issuer-specific MFA assurance to `ApplicationAccessResolver`. Resolve grants on each protected request, including idempotent replays. Return `401` for missing, invalid, expired, or revoked credentials and `403` for valid credentials with a missing or disabled RetailFlow account or insufficient grants. [RetailFlow API authorization contract](api-contract.md#authentication-and-authorization)
4. Sign-out clears the in-memory session and invokes the discovered OIDC end-session endpoint with the registered client ID and exact post-logout redirect. Auth0 also gets the provider session ID as `logout_hint` when available. Enable Auth0 OIDC logout discovery if the tenant requires it. A provider logout can ask for confirmation. Treat logout and revocation of an issued API credential as separate operations. [OIDC RP-Initiated Logout](https://openid.net/specs/openid-connect-rpinitiated-1_0.html) · [Auth0 OIDC logout](https://auth0.com/docs/authenticate/login/logout/log-users-out-of-auth0)

Mark business endpoints with `.RequireAuthorization()` specifying the appropriate [application access policy](authorization.md). They return a generic `WWW-Authenticate: Bearer` challenge and correlated Problem Details when authentication fails. Health probes retain their documented access rules. The bearer handler does not save access tokens, expose token-validation errors in responses, or emit its diagnostics to application log providers. The API logs request completion with the route template and correlation ID.

## Local Keycloak

For a reproducible local environment with the imported SPA client and a generated manager login, follow the [local sign-in quickstart](local-sign-in.md). The manual container and registration steps below are an alternative for a separately managed development realm. Both use the same loopback ports.

Run the official Keycloak image on loopback with a trusted local TLS certificate. For Windows development, the .NET 10 dev certificate can be exported as PEM files. Restrict the directory to your user before export. The key is unencrypted. Mount the dedicated directory read-only and keep it outside the checkout. Once `docker info` succeeds, use this one-time PowerShell setup to create the `retailflow-keycloak` container. The named volume keeps the realm and test users between starts. [Keycloak Docker guide](https://www.keycloak.org/getting-started/getting-started-docker) · [Keycloak TLS options](https://www.keycloak.org/server/all-config) · [.NET dev certificates](https://learn.microsoft.com/dotnet/core/tools/dotnet-dev-certs)

```powershell
$keycloakTls = Join-Path $env:LOCALAPPDATA 'RetailFlow/keycloak-tls'
New-Item -ItemType Directory -Force $keycloakTls | Out-Null
$env:KC_BOOTSTRAP_ADMIN_PASSWORD = Read-Host 'Unique local Keycloak bootstrap password' -MaskInput

try {
    dotnet dev-certs https --trust --export-path (Join-Path $keycloakTls 'localhost.pem') --format PEM --no-password
    if ($LASTEXITCODE -ne 0) { throw 'Local TLS certificate setup failed.' }

    . ./scripts/compose-images.ps1
    $image = (Get-RetailFlowImages).keycloak
    docker run --detach --cap-drop ALL --security-opt no-new-privileges --name retailflow-keycloak --publish 127.0.0.1:8443:8443 `
        --env KC_BOOTSTRAP_ADMIN_USERNAME=retailflow-bootstrap --env KC_BOOTSTRAP_ADMIN_PASSWORD `
        --env KC_HOSTNAME=https://localhost:8443 --env KC_HTTP_ENABLED=false `
        --env KC_HTTPS_CERTIFICATE_FILE=/tls/localhost.pem --env KC_HTTPS_CERTIFICATE_KEY_FILE=/tls/localhost.key `
        --mount "type=bind,source=$keycloakTls,target=/tls,readonly" `
        --mount type=volume,source=retailflow-keycloak-dev,target=/opt/keycloak/data `
        $image start-dev
    if ($LASTEXITCODE -ne 0) { throw 'Keycloak container creation failed.' }
} finally {
    Remove-Item Env:KC_BOOTSTRAP_ADMIN_PASSWORD
}
```

Use `docker stop retailflow-keycloak` and `docker start retailflow-keycloak` for routine restarts. Use the bootstrap administrator only to configure Keycloak. Keep the development instance and its Docker access local. Check startup with `docker logs --tail 40 retailflow-keycloak`, then open `https://localhost:8443/admin/`.

1. Create `retailflow-dev` and an OpenID Connect client named `retailflow-web-local`. Turn Client authentication off and Standard flow on. Disable Implicit flow, Direct access grants, and unused grant types. Require PKCE `S256` under the client's advanced settings. Enter the callback, post-logout redirect, and web origin from the table as exact values. Set the realm access-token lifetime to five minutes. [Keycloak server administration guide](https://www.keycloak.org/docs/latest/server_admin/)
2. In the client's dedicated client scope, add an **Audience** mapper with **Included Custom Audience** set to `retailflow-api-local`. Include it in the access token and keep it out of the ID token. Use the client scope evaluation screen to confirm `aud` before testing the SPA.

Keep the built-in `basic` client scope assigned by default. Its Subject mapper supplies the access-token `sub` used for RetailFlow account lookup. [Keycloak claims and client scopes](https://www.keycloak.org/docs/26.8.3/upgrading/)
### Local Admin MFA

Copy the Browser flow using the guide's **Creating a browser login flow with step-up mechanism** section. Bind the copied flow to the client. Use a password at level 1 and require OTP for level 2. Map `urn:retailflow:acr:mfa` to level 2 and enroll `demo-admin` for OTP before raising the client’s minimum ACR to that value. A client-wide minimum also requires other test accounts to enroll in OTP. The API grants Admin permissions only when the signed access token carries the configured assurance value from the local issuer.

## Hosted demo on Auth0

1. Create a dedicated tenant and a **Single Page Application** registration for `RetailFlow Demo Web`. Use Universal Login, restrict sign-up to operator-provisioned test identities, and register the exact deployed callback, logout URL, and origin from the table. Set the SPA's generated client ID in its deployment build settings. [Auth0 SPA registration](https://auth0.com/docs/get-started/auth0-overview/create-applications/single-page-web-apps)
2. Register a **RetailFlow Demo API** under **Applications → APIs** with the chosen API identifier and `RS256`. Set the five-minute token lifetime, turn off offline access, and configure the SPA to request this identifier as `audience`. Use the HTTPS tenant discovery document for endpoints and public signing keys. Give the SPA no Auth0 Management API permissions. [Auth0 API registration](https://auth0.com/docs/get-started/auth0-overview/set-up-apis)
3. Use a tenant plan with MFA and MFA customization through Actions. Enable OTP and **Customize MFA Factors using Actions** under **Security → Multi-factor Auth**. Scope two consecutive Post-Login Actions to the demo client and API. In the first Action, use `api.authentication.enrollWithAny` for a user without an OTP enrollment or `api.authentication.challengeWith` for an enrolled user. In the next Action, read the successful `mfa` method from `event.authentication.methods` and add its timestamp as Unix seconds in a namespaced access-token claim such as `https://retailflow-demo.example.com/claims/mfa_at`. The API accepts it only from the configured Auth0 issuer and within five minutes, with the clock-skew bound above. If an enrollment login provides no MFA timestamp, sign in again and complete the challenge before testing Admin access. An omitted, invalid, or stale timestamp supplies no Admin assurance. [Auth0 MFA enrollment](https://auth0.com/blog/using-actions-to-customize-your-mfa-factors/) · [Auth0 MFA Action ordering](https://support.auth0.com/center/s/article/using-actions-mfa-authentication-method-is-missing-on-first-login) · [Auth0 custom token claims](https://auth0.com/docs/secure/tokens/json-web-tokens/create-custom-claims)

## Accounts and RetailFlow roles

Create separate identities per provider. Choose unique passwords at the provider, provision OTP through its enrollment flow, and use controlled test inboxes if the hosted tenant requires email delivery. Capture each account's exact `sub` from an authenticated test login or the provider user record, and confirm it against the issued token. Use the exact discovery `iss` alongside it. Usernames and email addresses are for sign-in or display. Roles and memberships are assigned in RetailFlow and only current database grants authorize operations.

| Local test login | RetailFlow assignment | Expected access |
| --- | --- | --- |
| `demo-admin` | Global Admin | With MFA, manages access and reads historical records including `DEMO-CLOSED`. Store writes still need an explicit assignment at an active store. |
| `demo-manager` | Manager at `DEMO-NORTH` and `DEMO-CLOSED` | Reads inventory and its audit, creates and closes orders, and adjusts inventory at `DEMO-NORTH`. Store grants for `DEMO-CLOSED` are suspended. |
| `demo-associate` | Associate at `DEMO-SOUTH` | Reads and creates or closes orders at `DEMO-SOUTH`. Inventory adjustments require Manager. |
| `demo-viewer` | Viewer at `DEMO-NORTH`, revoked membership at `DEMO-SOUTH` | Reads at `DEMO-NORTH`. Writes and South access are denied. |
| `demo-disabled` | Disabled RetailFlow user with a retained North membership | Can sign in at the provider for the denial test. The API denies protected access. |

For local OIDC tests, run the [development access seed](local-configuration.md#seed-development-access-records) on a dedicated test database with these provider subjects. The [fictional database seed](local-postgresql.md#create-and-seed-the-disposable-demo) uses synthetic subjects for database demonstrations. For the hosted demo, bootstrap a verified global Admin through the deployment's audited operator process. An enabled Admin with MFA can then use `POST /api/v1/admin/users` to provision the verified subjects. In the opted-in local realm, [verified invitations](checkpoint-i-plus/registration-design.md) may create a pending account via the authenticated onboarding endpoint. No sign-in grants roles or store access. A user retrieves their current roles and permissions from `GET /api/v1/users/me`. [Account provisioning contract](api-contract.md#access-administration-and-operations)

## Credential revocation and release checks

The integration must enforce revocation in PostgreSQL on protected requests. Design a durable denylist keyed by issuer and a SHA-256 digest of the compact access token, retaining entries through token expiration plus clock skew. For account-wide incidents, keep a per-account UTC token cutoff, reject tokens with `iat` at or before that cutoff, and disable the account while operators terminate provider sessions and revoke any refresh grants. Once remediation is complete, re-enable access only for fresh sign-ins. Log the audited operator decision and never the credential. If the revocation lookup fails, return `503` and serve no protected data. Provider logout and refresh-token revocation leave self-contained access tokens valid until expiry unless the API enforces this check. [Auth0 access-token invalidation](https://support.auth0.com/center/s/article/Invalidate-the-API-token-after-user-logout)

Before enabling hosted sign-in, verify discovery from both the browser and API host. Match `issuer` and `jwks_uri` to the intended provider. Use the fixture accounts to exercise the following release checks once the middleware and SPA are wired.

```powershell
$issuer = 'https://localhost:8443/realms/retailflow-dev'
$metadata = Invoke-RestMethod "$($issuer.TrimEnd('/'))/.well-known/openid-configuration"
if ($metadata.issuer -cne $issuer) { throw 'The discovery issuer does not match the configured issuer.' }
$metadata | Select-Object issuer, jwks_uri, code_challenge_methods_supported, end_session_endpoint
```

| Check | Expected result |
| --- | --- |
| Login, callback, and logout | Exact callbacks succeed. An unregistered callback fails. Logout clears browser state and returns only to the registered URL. |
| API token validation | A valid API access token for an enabled, provisioned account reaches `/api/v1/users/me`. An ID token or a token with a wrong signature, issuer, audience, or lifetime returns `401`. |
| Authorization and MFA | Exercise the account matrix. Removing a store grant denies the next request. Missing or stale MFA blocks Admin actions. A new verified MFA session restores eligible Admin access. |
| Revocation before expiration | Reuse the still-unexpired token after individual or account-wide credential revocation and expect `401`. Replay with a revoked store membership and expect `403`. |
| Failure and logs | An unavailable revocation store yields `503` on protected requests. Logs and traces contain no raw tokens, credentials, or OTP data. |

The bearer middleware tests use fixture-generated signing keys and an in-process OIDC discovery and JWKS response. Run them from the repository root. Keep provider login, MFA enrollment, audience, and logout checks in a dedicated staging smoke run so normal pull requests need no Auth0 account or credentials. [RetailFlow threat-model checks](threat-model.md#security-requirements-and-verification)

```powershell
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj --filter 'FullyQualifiedName~JwtAuthenticationTests'
```
