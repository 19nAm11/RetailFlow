# RetailFlow secret management

## Audit and boundaries

The 2026-12-23 local review found no confirmed live credentials in the publishable tree, reachable Git history or compiled frontend. It found generated credentials and TLS files in an ignored checkout directory. The development launcher now keeps them outside the repository. It also avoids passing the PFX export password in command arguments.

| Surface | Findings and safeguards |
| --- | --- |
| Source, documentation, tests | Loopback probe strings, test identities and example placeholders are synthetic. Never reuse them for services. Review new fixtures, logs, screenshots, dumps, benchmark reports and archives before sharing. |
| Compose and Keycloak | Base Compose requires a PostgreSQL password. The broker entrypoint rejects empty and guest credentials. The auth override requires local values and mounts only the PFX and Mailpit auth file into their respective containers, read-only. Imported development users have no passwords. The SPA is a public PKCE client. |
| API and Worker | Tracked appsettings leave private connection settings empty. Supply the database separately to both hosts, AMQP to the Worker and optional catalog Redis to the API. Issuer, audience, MFA claim names and public client ID are configuration. |
| Browser | Use [frontend/.env.example](../frontend/.env.example). The Vite config explicitly defines public fields and rejects unexpected `VITE_` names. Local TLS paths and proxy settings are server-side. Any allowed value can still be public, including variable expansions. Never interpolate a credential into a public setting or put private files in `public/`. [Vite environment guidance](https://vite.dev/guide/env-and-mode) |
| GitHub Actions | CI and performance workflows need no deployment credentials. Checkout does not retain Git credentials. Keep pull requests isolated from production secrets, self-hosted deployment runners and privileged environments. Limit artifacts to reviewed outputs. Treat test results as potentially sensitive. |

[CI](../.github/workflows/ci.yml) runs checksum-pinned Gitleaks with redaction on the fresh candidate, fetched history and built site. [Configuration tests](../tests/ci/secret-settings.tests.ps1) check templates, realm and service bindings. The [rule exception](../.gitleaks.toml) covers three exact recorded source hashes. Run the following with verified Gitleaks 8.30.1 in a clean, full clone before installing dependencies. Scan the built site again before publishing.

```powershell
pwsh -NoProfile -File tests/ci/secret-settings.tests.ps1
gitleaks git . --log-opts="--all --diff-merges=first-parent" --redact=100 --no-banner
$env:RUNNER_TEMP = (New-Item -ItemType Directory -Force TestResults/secret-scans).FullName.Replace('\','/')
$scanner = (Get-Command gitleaks).Source.Replace('\','/')
bash scripts/scan-secret-candidate.sh $scanner
bash tests/ci/secret-scan.tests.sh $scanner
npm --prefix frontend ci
npm --prefix frontend run build
gitleaks dir frontend/dist --redact=100 --no-banner
```

The candidate scanner copies tracked and non-ignored untracked files into temporary storage. It scans plain files independently of archive detection, explicitly expands gzip evidence and scans other recognized archives separately. This addresses the false compressed-file detection observed during the final security review. The regression test checks harmless source and gzip markers, corrupted gzip input and successful clean scans. Unreachable commits, forks, remote CI logs and artifacts, cloud settings and live access policies were outside this local verification.

## Development storage

- For the [Windows sign-in stack](local-sign-in.md), use `pwsh -NoProfile -File scripts/local-auth.ps1 Setup`. The private directory is `%LOCALAPPDATA%/RetailFlow/local-auth`. Its ACL restricts access to the current user. The files contain plaintext credentials and a PEM key. Use a trusted workstation with disk encryption, keep them out of synced folders and restrict Docker access. Anyone controlling the user or Docker can potentially read these values.
- For older checkouts, stop the hosts and Compose project first. Run `pwsh -NoProfile -File scripts/local-secret-store.ps1 -Migrate` once, then Setup to refresh bind mounts. This preserves accounts and volumes. The launcher shares one development stack per Windows user. Never point it at production.
- For standalone Compose, use [the root template](../.env.example) with a private file outside the checkout and `docker compose --env-file <private-file> up -d postgres`. Use separate, random local passwords. Keep application connection strings out of the Compose file. Shell overrides take precedence. Validate with `config --quiet`. Rendered configuration, inspect output and environment dumps can disclose values.
- For standalone .NET hosts follow [the masked-input, stdin setup](local-configuration.md). Each project uses a separate User Secrets ID. These files are unencrypted and for development only. Clear stale shell overrides and never paste secret listings into reports. [Microsoft User Secrets](https://learn.microsoft.com/en-us/aspnet/core/security/app-secrets?view=aspnetcore-10.0)

## Azure Container Apps deployment

This is a deployment mapping for the planned Azure environment. It creates no resources and reads no credentials. Use separate vaults per environment, separate system-assigned managed identities per host and a separate migration identity. Enable the identities before configuring references. Give each runtime identity Key Vault Secrets User access only to its required secrets. Verify vault network access from the workload. Keep credential creation and rotation privileges with operators.

| Secret name | Store as a complete value in Key Vault | Consumer |
| --- | --- | --- |
| `retailflow-api-db` | Least-privilege PostgreSQL connection string | API |
| `retailflow-worker-db` | Separate PostgreSQL connection string | Worker |
| `retailflow-worker-amqp` | TLS broker URI with encoded credentials | Worker |
| `retailflow-api-redis` | TLS cache connection string when enabled | API |
| `retailflow-migration-db` | Dedicated schema-owner connection | Migration job |
| `retailflow-topology-amqp` | Dedicated topology provisioning URI | Topology job |
| `retailflow-recovery-db` | Restricted outbox recovery connection | Recovery job |
| `retailflow-recovery-amqp` | Restricted replay and dead-letter URI | Recovery job |
| `retailflow-rebuild-db` | Restricted analytics rebuild connection | Rebuild job |

Enter values through the secure vault interface or approved secret provisioning service. Never use plaintext deployment parameters, shell history, IaC outputs or PR jobs. Generate the references locally with your vault name.

```powershell
$vault = Read-Host 'Environment vault name'
$api = ./scripts/container-app-secrets.ps1 -Service Api -VaultName $vault
$worker = ./scripts/container-app-secrets.ps1 -Service Worker -VaultName $vault
$api | ConvertTo-Json -Depth 5
$worker | ConvertTo-Json -Depth 5
```

Merge each host's `secrets` into `properties.configuration.secrets` and `env` into its own `properties.template.containers[].env` by name. Remove duplicate plaintext settings. Preserve unrelated entries. For caching add `-WithRedis` to the API command and configure `Redis__Enabled=true` and the catalog namespace. Supply public authentication settings separately. Use an approved deployment environment with federated workload identity. Verify reference resolution, readiness, a scoped API read and Worker processing without logging values. Test that each identity is denied unrelated secrets. [Container Apps Key Vault references](https://learn.microsoft.com/en-us/azure/container-apps/manage-secrets)

## Planned rotation

1. Record owner, environment, dependent applications and change window. Generate an independent replacement at the issuer. Where supported, keep both credentials valid briefly during cutover.
2. Update the relevant local store or publish a new vault version. These references are versionless. Container Apps checks for newer versions within 30 minutes and restarts active revisions consuming them through environment variables. For urgent changes explicitly roll and verify every serving revision. [Azure version behavior](https://learn.microsoft.com/en-us/azure/container-apps/manage-secrets)
3. Reconnect clients, verify application behavior, then revoke the old credential and terminate old sessions. Confirm rejection with a controlled check. Record version IDs, timestamps and evidence without values. Never roll back to a compromised key.

| Credential | Cutover details |
| --- | --- |
| PostgreSQL, broker and Redis | Change the actual role, broker user or cache key first. Update both database consumers as applicable. Recycle pools and worker connections. Verify reads, publishing, acknowledgement and cache access. Changing Compose initialization values alone does not rotate persisted accounts. Preserve volumes. |
| Keycloak, manager and inbox | Change passwords at the provider, revoke sessions and update matching private files. Changing the bootstrap variable alone does not reset an existing administrator. Replace Mailpit auth and recreate its container. Treat exposed invitation and recovery links as compromised. |
| TLS and signing material | Replace compromised private keys and certificates, refresh trust, mounts and clients, then revoke old trust. Re-exporting the same private key with a new password is insufficient. Use the provider's signing-key and token revocation procedure for signing keys. |
| CI or cloud credentials | Revoke affected tokens and sessions, review grants and deployment history, replace any necessary environment-scoped references and prefer short-lived federation. |

## Accidental exposure

1. **Immediately revoke or disable the exposed credential at its issuer.** Notify the security owner privately, restrict affected jobs or deployments, invalidate dependent sessions and rotate reused credentials. Do not wait for Git cleanup. [GitHub sensitive data response](https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/removing-sensitive-data-from-a-repository)
2. Preserve restricted evidence of the first exposure time, commit or run IDs, paths, affected systems and privileges. Do not copy the value into tickets, chat, logs or screenshots. Examine provider, database, vault, registry and CI audit records for misuse through revocation. Escalate suspected data access to incident and privacy owners.
3. Replace references, redeploy and verify recovery. Remove leaked files from current source and invalidate affected builds, CDN caches, logs, artifacts, images and releases. Coordinate any necessary history rewrite with repository owners, collaborators, fork owners and GitHub Support. A deletion commit leaves older copies accessible.
4. Rescan the candidate, reachable history and rebuilt assets. Verify old access is revoked and new access is least privilege. Document residual copies, notifications, timeline, owner and preventive test before closing the incident.
