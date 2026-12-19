# Sign in to RetailFlow locally

Use PowerShell 7.3 or newer on Windows with Docker Desktop running Linux containers, the repository’s .NET SDK, and Node.js 24. The local setup uses the RetailFlow Keycloak realm and a dedicated PostgreSQL database. RabbitMQ and the Worker support reservation expiration and background messaging. Redis is optional.

From the repository root, run setup. Accept the Windows trust prompt for the localhost .NET development certificate if it appears. On subsequent runs, setup reuses the volumes, credentials, and development frontend settings.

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
| RetailFlow OIDC discovery | [retailflow-dev discovery](https://localhost:8443/realms/retailflow-dev/.well-known/openid-configuration) |
| PostgreSQL and RabbitMQ | `127.0.0.1:15432` and `127.0.0.1:5672` |

Use the HTTPS web address above. It is the exact origin registered with Keycloak. Vite proxies same-origin requests under `/api/v1` to the loopback API. The provider’s browser origin is limited to the HTTPS frontend, and Keycloak only accepts the registered `/auth/callback` and `/signed-out` redirects.

The root is public. Choose **Sign In**, or open the [protected workspace](https://localhost:5173/app) to sign in as `demo-manager`. Setup saves its generated password on line two of the ignored file `secrets/local-auth/manager-login.txt`. Select **Demo North** to browse the store’s catalog, inventory, orders, and analytics. The database contains the existing access fixtures and store records. Products, stock, and sales start empty.

The manager can perform store-scoped operations. Store and product administration require a RetailFlow Admin with verified MFA. To exercise administration, sign in to the local Keycloak console as `retailflow-bootstrap` using the generated password in `secrets/local-auth/.env`. Set a unique password for `demo-admin` and configure and enroll the OTP flow before using the Admin account. Other imported test identities have no passwords until one is assigned in Keycloak. [Keycloak MFA setup](oidc-authentication.md#local-admin-mfa)

## Verify the running stack

```powershell
Push-Location frontend
try { node --use-system-ca scripts/smoke-local-auth.cjs } finally { Pop-Location }
```

The smoke check uses the real provider, browser, and API. It checks trusted discovery, the exact login callback, store authorization, protected navigation, and provider logout. It uses the local manager credentials without printing passwords or tokens.

If Vite was already running before setup, reload the HTTPS URL after it restarts. If the login page still reports that sign-in is unavailable, stop Vite and run the Web command again. Check that `frontend/.env.development.local` uses the issuer, audience, client ID, and TLS paths from `frontend/.env.development.example`. If startup reports a port conflict, stop the other process using that port before starting this stack. The local realm registers fixed loopback addresses.

Stop the terminal hosts with Ctrl+C. To stop the containers and keep the volumes and accounts, run the following command from the repository root.

```powershell
docker compose -p retailflow-auth-local --env-file secrets/local-auth/.env -f compose.yaml -f compose.local-auth.yaml --profile dev stop
```
