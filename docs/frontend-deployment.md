# Deploy the RetailFlow frontend to Azure Static Web Apps

Use the approved **Azure Static Web Apps Standard** site in `rg-retailflow-demo`. The React bundle and `/api/v1` share its public HTTPS origin. The workspace routes serve a static entry document without business data. RetailFlow requires a valid Auth0 access token and current application grants before it opens the workspace. The deployment script targets an existing site and does not provision Azure resources or change authorization policies.

## Configure the existing target

1. From the approved Azure subscription, confirm the existing site name, Standard plan and default `*.azurestaticapps.net` hostname. Use that hostname for this release. The deployment script reads it from the selected resource. Confirm HTTPS certificate validity for the site.
2. Follow the [phased API link procedure](../deploy/azure/README.md#3-bring-up-the-verified-runtime-contract-and-release-the-frontend). Verify private HTTPS probes on 8081, then complete the link with forwarding disabled. Only `linked-demo` may trust the approved proxy peers. Keep the platform's Azure Static Web Apps provider exclusive, with its registered client, no excluded paths, and `globalValidation.unauthenticatedClientAction` set to `Return401` or `Return403`. This [Container Apps setting](https://learn.microsoft.com/en-us/azure/templates/microsoft.app/2025-07-01/containerapps/authconfigs) controls requests outside the link. RetailFlow still requires its own Auth0 bearer credential for protected routes.
3. In the dedicated demo Auth0 tenant, use a **Single Page Application** with Universal Login, authorization code and PKCE `S256`. Use a public client ID, the exact discovery issuer including the trailing slash, and the same API audience configured on ASP.NET Core. Enable discovery of the OIDC logout endpoint. Limit all URL entries to the selected public hostname. [RetailFlow Auth0 configuration](oidc-authentication.md#hosted-demo-on-auth0) · [Auth0 application settings](https://auth0.com/docs/get-started/applications/application-settings)

| Auth0 setting | Value for the selected `https://<site>.azurestaticapps.net` |
| --- | --- |
| Allowed Callback URLs | `https://<site>.azurestaticapps.net/auth/callback` |
| Allowed Logout URLs | `https://<site>.azurestaticapps.net/signed-out` |
| Allowed Web Origins | `https://<site>.azurestaticapps.net` |
| Allowed Origins (CORS), when required for browser token exchange by tenant settings | `https://<site>.azurestaticapps.net` |

Leave RetailFlow API CORS origins empty in this profile. Browser API requests use `/api/v1` on the frontend origin, while Auth0 handles its own browser origin rules. Keep provider secrets, deployment tokens and management credentials out of `VITE_*` values and source files. [Auth0 web origins and CORS](https://support.auth0.com/center/s/article/What-is-the-difference-between-Allowed-Origins-CORS-and-Allowed-Web-Origins)

## Build and publish

Install Node 24, PowerShell 7.3+, Azure CLI, the reviewed Azure Static Web Apps CLI `2.1.0`, and checksum-verified Gitleaks `8.30.1`. Use Azure sign-in with read access to the approved site, linked backend, Container Apps authentication configuration and current demo API revision. Run the hosted preflight from outside the app VNet to verify the direct-origin boundary. Publishing also requires permission to retrieve the site deployment token. `-Publish` writes to that named site's production environment, which serves the RetailFlow demo. Obtain the release approval before adding the switch. [SWA CLI deploy commands](https://learn.microsoft.com/en-us/azure/static-web-apps/static-web-apps-cli-deploy)

```powershell
$ErrorActionPreference = 'Stop'
$subscription = [guid](Read-Host 'Approved Azure subscription ID')
$site = Read-Host 'Existing RetailFlow Static Web App resource name'
$issuer = Read-Host 'Exact demo Auth0 HTTPS issuer including its trailing slash'
$clientId = Read-Host 'Public Auth0 SPA client ID'
$audience = Read-Host 'Demo RetailFlow API audience'
$release = @{ SubscriptionId = $subscription; StaticSiteName = $site; Issuer = $issuer; ClientId = $clientId; Audience = $audience }
./scripts/deploy-frontend.ps1 @release
# After approval and a successful preflight:
./scripts/deploy-frontend.ps1 @release -Publish
```

`npm run build:azure` ignores local `.env` files, takes its public configuration from the process and includes the reviewed [static route manifest](../deploy/azure/staticwebapp.config.json). The package step rejects unexpected files or missing rewrite targets. The release script checks the exact backend resource and platform authentication, verifies Auth0 discovery and the active revision's port bindings, private probes, explicit peers, issuer and audience, then scans `frontend/dist` with redacted output. It checks the HTTPS redirect, the linked API's anonymous `401`, 404 for linked health routes, denial at the direct origin before the app handles the request, and denial of CORS to an unapproved origin. It retrieves the site deployment token only after these gates pass. After upload it rechecks the origin boundary, static routes, nested entries and missing assets.

The manifest routes known public pages to their prerendered documents. Known private links and both auth redirects serve the non-indexed SPA shell. Dynamic order and store detail prefixes also serve the shell so React can validate the ID. Missing public pages and assets return HTTP `404`. The route manifest leaves `/api` to Azure linking with no global SPA fallback or response override. [Azure routing configuration](https://learn.microsoft.com/en-us/azure/static-web-apps/configuration)

## Verify the hosted release

Use a clean browser profile and an approved fictional demo account with the minimum store access needed. Record results and the deployed revision without saving credentials, callback query strings, or authorization headers.

- [ ] Open the default HTTP URL and confirm it redirects to HTTPS. Open `/demo/inventory` directly and then reload it.
- [ ] Open `/app/inventory/movements` and a known order detail URL in fresh tabs. Confirm protected content waits for sign-in. After Auth0 sign-in, confirm the callback restores the requested route and `/api/v1/users/me` succeeds using the same site origin.
- [ ] Use a short-lived demo token or wait for the configured lifetime. Keep the nested workspace route open until **Sign in again** appears. Refresh and confirm the screen preserves the internal destination. Reauthenticate and confirm it restores the same route.
- [ ] Sign out and verify `/signed-out` renders directly. Reopen the protected URL and confirm sign-in is required. Confirm anonymous API requests and cross-store access are still denied and direct Container Apps origin access stays blocked.
- [ ] Request a missing asset and an unknown public page. Confirm HTTP `404`. Confirm private HTML sends `Cache-Control: no-store` and the no-index headers.

If the API preflight fails, keep the existing site release in place and diagnose the link, forwarded HTTPS or issuer configuration. If post-publication checks fail, follow the existing protected release process to republish the previous verified bundle for this same site and issuer.

## Local verification

From `frontend`, run `npm ci`, install Chromium with `npm exec -- playwright install chromium`, and run `npm run test:e2e:azure` with OpenSSL on your `PATH`. On Windows, you can set `OPENSSL_BIN` to the OpenSSL executable from Git for Windows. The test creates a disposable localhost certificate and builds a separate production-mode fixture under `test-results/azure-site`. It serves the fixture over HTTPS in the official SWA emulator and exercises nested routes, PKCE callback restoration, logout, expiration, reload and the secret canaries without real provider credentials. The emulator cannot verify the actual Azure gateway, Auth0 tenant or linked Container App.

Local verification passed for the production build, static preview checks, lint, formatting, TypeScript, 156 Vitest tests, and all eight Chromium scenarios on the SWA HTTPS emulator. The emulator now exercises every anonymous page with identity and business traffic blocked. The redacted Gitleaks scan found no leaks in the production-mode fixture. The deployment-script tests verified that failed scans or API preflight checks stop publication and that the deployment credential is present only during the publish command. The live upload and hosted checklist remain pending. See the [Checkpoint M acceptance report](checkpoint-m-acceptance-report.md) for transport and approval requirements.
