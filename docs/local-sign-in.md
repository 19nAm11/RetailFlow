# Sign in to RetailFlow locally

Use PowerShell 7.3 or newer on Windows with Docker Desktop running Linux containers, the repository’s .NET SDK, and Node.js 24. The local setup uses the RetailFlow Keycloak realm and a dedicated PostgreSQL database. RabbitMQ and the Worker support reservation expiration and background messaging. Redis is optional.

**Upgrading an older checkout** — If `secrets/local-auth` contains credentials, stop the local hosts and the `retailflow-auth-local` project in Docker Desktop first. Run `pwsh -NoProfile -File scripts/local-secret-store.ps1 -Migrate` once. This verifies each copy before removing its original and updates the standard Vite TLS paths. Resolve any conflicting copies privately. Follow the [secret handling guide](secret-management.md) for permissions and rotation.

If an earlier setup created `retailflow-auth-local_postgres-data`, complete the [Bookworm-to-Alpine logical migration](local-postgresql.md#migrate-an-existing-bookworm-volume) before running Setup. Setup checks for the legacy volume so it does not initialize a new database in place of your existing data.

From the repository root, run setup. Accept the Windows trust prompt for the localhost .NET development certificate if it appears. On subsequent runs, setup reuses the volumes, credentials, and development frontend settings. Setup provisions distinct API and Worker database logins, migrates as the schema owner, and configures the restricted Worker broker user. Stop older API and Worker processes before upgrading so they can restart with the restricted credentials. See [infrastructure access](infrastructure-access.md).

```powershell
pwsh -NoProfile -File scripts/local-auth.ps1 Setup
```

Start each host from the repository root in a separate PowerShell terminal.

```powershell
pwsh -NoProfile -File scripts/local-auth.ps1 Api
pwsh -NoProfile -File scripts/local-auth.ps1 Worker
pwsh -NoProfile -File scripts/local-auth.ps1 Web
```

| Service | Local address |
| --- | --- |
| RetailFlow web app | [https://localhost:5173](https://localhost:5173/) |
| RetailFlow API | [http://127.0.0.1:5080](http://127.0.0.1:5080/health/ready) |
| Keycloak administration | [https://localhost:8443/admin/](https://localhost:8443/admin/) |
| Mailpit development inbox | [http://127.0.0.1:8025](http://127.0.0.1:8025/) |
| RetailFlow OIDC discovery | [retailflow-dev discovery](https://localhost:8443/realms/retailflow-dev/.well-known/openid-configuration) |
| PostgreSQL and RabbitMQ | `127.0.0.1:15432` and `127.0.0.1:5672` |

Use the HTTPS web address above. It is the exact origin registered with Keycloak. Vite proxies same-origin requests under `/api/v1` to the loopback API. The provider’s browser origin is limited to the HTTPS frontend, and Keycloak only accepts the registered `/auth/callback` and `/signed-out` redirects.

The root is public. Choose **Sign In**, or open the [protected workspace](https://localhost:5173/app) to sign in as `demo-manager`. Setup saves its generated password on line two of the private file `%LOCALAPPDATA%/RetailFlow/local-auth/manager-login.txt`. Select **Demo North** to browse the store’s catalog, inventory, orders, and analytics. The database contains the existing access fixtures and store records. Products, stock, and sales start empty.

The manager can perform store-scoped operations. Store and product administration require a RetailFlow Admin with verified MFA. To exercise administration, sign in to the local Keycloak console as `retailflow-bootstrap` using the generated password in `%LOCALAPPDATA%/RetailFlow/local-auth/.env`. Set a unique password for `demo-admin` and configure and enroll the OTP flow before using the Admin account. Other imported test identities have no passwords until one is assigned in Keycloak. [Keycloak MFA setup](oidc-authentication.md#local-admin-mfa)

## Invite a development user

Run Setup and restart the API after upgrading. Setup enables the invitation client on this local API and applies the database migration. From the repository root, choose a fresh fictional username with the prefix `invite-` and 3 to 24 lowercase letters or digits.

```powershell
pwsh -NoProfile -File scripts/local-auth.ps1 Invite -Username invite-sample
```

1. Open [Mailpit](http://127.0.0.1:8025/). The private file `%LOCALAPPDATA%/RetailFlow/local-auth/mailpit-auth` contains its username and password separated by a colon. Treat access to this local inbox as privileged. No external email is sent.
2. Follow the link sent to `invite-sample@retailflow.invalid` within 30 minutes. Confirm your email and complete your fictional profile and password at Keycloak. If delivery failed or the link expired, resend the required actions from the provider console. The script never overwrites an existing username.
3. Return to [Get Started](https://localhost:5173/register), choose **Continue to sign in** and sign in with the username. Expect pending approval. Follow the [administrator approval procedure](checkpoint-i-plus/registration-design.md#enrollment-lifecycle) and choose **Check access**. To explore immediately with existing permissions, use the separate manager account above.

For an automated live check, use a **different, unused** invite. The script consumes the email, sets and resets a generated password entirely at the provider and leaves a pending fictional account with no grants. It prints no passwords or action URLs.

```powershell
pwsh -NoProfile -File scripts/local-auth.ps1 Invite -Username invite-smoketest
node --use-system-ca frontend/scripts/smoke-local-invitation.cjs invite-smoketest
```

## Verify the running stack

```powershell
Push-Location frontend
try { node --use-system-ca scripts/smoke-local-auth.cjs } finally { Pop-Location }
```

The smoke check uses the real provider, browser, and API. It checks trusted discovery, the exact login callback, store authorization, protected navigation, and provider logout. It uses the local manager credentials without printing passwords or tokens.

If Vite was already running before setup, reload the HTTPS URL after it restarts. If the login page still reports that sign-in is unavailable, stop Vite and run the Web command again. Check that `frontend/.env.development.local` uses the issuer, audience, client ID, and TLS paths from `frontend/.env.development.example`. If startup reports a port conflict, stop the other process using that port before starting this stack. The local realm registers fixed loopback addresses.

Stop the terminal hosts with Ctrl+C. To stop the containers and keep the volumes and accounts, run the following command from the repository root.

```powershell
pwsh -NoProfile -File scripts/local-auth.ps1 Stop
```
