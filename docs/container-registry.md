# API and Worker image publication

The [ACR publication workflow](../.github/workflows/publish-images.yml) is manually dispatched from `main` through the `registry-publication` GitHub environment. It publishes Linux amd64 images to the `retailflow-api` and `retailflow-worker` repositories. Each release gets its full 40-character Git SHA and can also get an alias such as `v1.2.3` or `v1.2.3-rc.1`. Workloads deploy the recorded `registry/repository@sha256:…` references. This workflow publishes images only. It does not deploy Container Apps or release the frontend or migration job.

## Configure access

1. Use the ACR Basic registry from the [Azure foundation](../deploy/azure/README.md). Keep the registry admin user disabled. It uses registry RBAC mode. Give each Container Apps or job identity only `AcrPull` as configured for deployment. Pull credentials never enter either image.
2. Use a separate Microsoft Entra publishing identity. Grant it `AcrPush` for upload and metadata changes and `Container Registry Data Importer and Data Reader` for server-side promotion and registry metadata reads. Scope grants to the one registry. These permissions allow registry-wide publication in this RBAC mode. Keep deletion and unrelated Azure administration with separate operators. [Deployment identity configuration](azure-deployment-identity.md) · [ACR permissions reference](https://learn.microsoft.com/en-us/azure/container-registry/container-registry-rbac-built-in-roles-overview)
3. Configure GitHub OIDC federation with issuer `https://token.actions.githubusercontent.com`, subject `repo:19nAm11@152762472/RetailFlow@1488021785:environment:registry-publication`, and audience `api://AzureADTokenExchange`. Restrict the GitHub environment to `main` and configure the intended approvers in repository settings. Set environment variables `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`, `AZURE_ACR_NAME`, and `AZURE_ACR_RESOURCE_GROUP` as GitHub environment **variables**. These are identifiers. The action exchanges the GitHub OIDC token for short-lived Azure credentials. [GitHub OIDC for Azure](https://docs.github.com/en/actions/how-tos/security-for-github-actions/security-hardening-your-deployments/configuring-openid-connect-in-azure) Run the [read-only environment check](azure-deployment-identity.md#acceptance-and-revocation) before publication. Reject scan reports without explicit zero secret matches and zero High/Critical findings for each candidate image.

### Registry-only solo-maintainer policy

The independent-review policy remains the default. RetailFlow's solo operator can explicitly opt in to manual publication of backend images or the database initializer to the existing staging ACR. **A single maintainer can initiate publication without a second human reviewer.** CI, main-only selection, scans and digest verification reduce release risk. They do not provide independent approval or protect against compromise of the maintainer's account or trusted `main` code.

1. In **Settings → Environments → registry-publication**, restrict deployments to the selected branch `main` with no tag rules. For solo publication, remove the independent-review requirement from this environment rather than configuring a self-approving reviewer. Retain the required `PR quality gate` ruleset on `main`. Check administrator bypass policy separately.
2. Set the environment variable `RETAILFLOW_REGISTRY_APPROVAL_MODE` to exactly `solo-maintainer` in `registry-publication`. Avoid defining this opt-in repository-wide. An unset value uses the independent-review check. Other values cause the manual workflow to stop.
3. Use the existing federated registry publisher and its registry-scoped assignments. Both manual workflows pin `rfdemockmuhabte5aqa` in `rg-retailflow-staging` and reject an enabled ACR admin account. Confirm the configured client, tenant and subscription IDs and the exact branch policy before publishing.
4. Verify the environment before dispatching. Set the local value from the actual GitHub environment setting for this check. The workflow reads the setting again before Azure login.

```powershell
$env:RETAILFLOW_REGISTRY_APPROVAL_MODE = gh variable get RETAILFLOW_REGISTRY_APPROVAL_MODE --repo 19nAm11/RetailFlow --env registry-publication
./scripts/test-release-environments.ps1 -Authenticated -Environments registry-publication -SoloMaintainer
gh workflow run publish-images.yml --repo 19nAm11/RetailFlow --ref main
```

`staging`, `demo`, and the existing staging deployment workflow receive no solo exception. For the initializer use its separate [publication procedure](staging-database-initialization.md#publish-through-github-actions-after-approval).

### Tenant-only login and ACR access

Both manual publishers sign in with `allow-no-subscriptions: true` because their identity is scoped to one registry. Keep `AZURE_TENANT_ID` and `AZURE_SUBSCRIPTION_ID` configured in `registry-publication`. The publisher checks the token tenant and uses the subscription ID only in the ARM resource address. It uses a direct authenticated HTTPS GET to verify the registry ID, name, login server, disabled admin account, and classic registry RBAC mode. This avoids the subscription lookup triggered by `az rest` and `az acr` commands. [Pinned Azure Login implementation](https://github.com/Azure/login/blob/dd104cccd42cbd608de2c6d3d0c5822097a29b4e/src/Cli/AzureCliLogin.ts) · [Registry GET API](https://learn.microsoft.com/en-us/rest/api/container-registry/registries/get?view=rest-container-registry-2025-11-01)

Set `registry-publication/AZURE_CLIENT_ID` to the staging publisher's client ID, `207c1e28-5214-4a10-850d-9cd97bf0f855`. Azure OIDC login can succeed for a different application with its own federated credential. Before HTTP calls, the publisher checks the client, tenant and audience in the tokens returned by Azure CLI. If the publisher identity is replaced, update both this GitHub environment variable and the client ID check in [acr-tenant-publication.ps1](../scripts/acr-tenant-publication.ps1) after verifying the replacement's role scopes.

The publisher requests separate Entra tokens for `https://management.azure.com/` and `https://containerregistry.azure.net`. Only the ARM token authenticates the metadata GET. After the GET succeeds, the publisher checks that the ACR token identifies the same service principal, exchanges it at the verified registry's `/oauth2/exchange` endpoint, and supplies the refresh token to Docker through stdin with a temporary credential configuration. A separate exchange requests repository metadata read and write scope for tag and manifest operations. [ACR token exchange API](https://learn.microsoft.com/en-us/rest/api/registry-dataplane/authentication/exchange-aad-access-token-for-acr-refresh-token?view=rest-registry-dataplane-2021-07-01)

Keep both existing assignments at `/subscriptions/<staging-subscription-id>/resourceGroups/rg-retailflow-staging/providers/Microsoft.ContainerRegistry/registries/rfdemockmuhabte5aqa`. **Container Registry Data Importer and Data Reader** grants `Microsoft.ContainerRegistry/registries/read`, `Microsoft.ContainerRegistry/registries/importImage/action`, and registry data reads. **AcrPush** supplies push and metadata writes in classic registry RBAC. A registry GET denial calls for checking the configured client, tenant, target ID and role scopes. ARM can scope asynchronous operation-status access outside the registry. If ARM accepted the import but the status URL returns HTTP 403, the publisher checks the exact tag through ACR within the import verification window. A missing or different digest, or a lock denial, prevents a verified receipt. [ACR built-in roles](https://learn.microsoft.com/en-us/azure/container-registry/container-registry-rbac-built-in-roles-overview) · [ARM asynchronous operation permissions](https://learn.microsoft.com/en-us/azure/azure-resource-manager/management/async-operations#permission-for-tracking-async-status)

On a metadata GET failure, the job reports the HTTP status, recognized ARM error code, expected action and scope, token tenant/client/principal IDs, and valid request or correlation IDs. It omits the raw ARM message and authorization headers. Compare the token principal ID with the principal on the exact ACR role assignments. The read-only identity and role checks are in the [initializer runbook](staging-database-initialization.md#publish-through-github-actions-after-approval).

## How immutable publication works

1. The build requires a clean checkout and archives the selected Git commit as the build context. Untracked and ignored workstation files stay outside the archive. Both candidates carry the same `org.opencontainers.image.revision` label.
   In the two manual workflows, a build job without Azure permissions scans source and images and uploads a two-day artifact. A separate publish job checks out the same dispatch SHA. It downloads the named artifact from that run and verifies its manifest against the build job's SHA-256 output, then checks the image archive and every scan evidence file against that manifest. The publisher runs no container from the downloaded artifact. Only the publisher requests an Azure token. Receipts record the approval mode and artifact manifest digest.
2. The publisher checks the label, platform, and scanned image ID for both candidates. It checks both repositories for the requested commit tag and optional release alias before uploading anything. Any existing destination is a conflict, even if a prior upload used the same commit.
3. Docker only pushes unique `stage-…` tags. The publisher compares the push digest with registry metadata and imports from that digest with explicit `NoForce`. ACR refuses an import if another writer has claimed the destination, including between the existence check and import. [ACR import API](https://learn.microsoft.com/en-us/rest/api/container-registry/registries/import-image?view=rest-container-registry-2025-11-01)
4. The publisher applies and reads back write and delete locks on each tag and its manifest. A manual publication receipt records the commit, digest, `locksVerified: true`, and per-tag `promotionVerification`. `arm-confirmed` records ARM success. `registry-observed` proves the expected digest was observed after ARM accepted the request but cannot attribute who created the tag if another writer claimed it with the exact same digest. A writer outside this workflow may still change a tag before its lock is applied. The publisher checks its digest around the lock request, and deployments use the receipt's digest references. Azure allows authorized actors to change locks after publication. [ACR tag and manifest locks](https://learn.microsoft.com/en-us/azure/container-registry/container-registry-image-lock)

Publication is not transactional across repositories and tags. A failed run may leave staging tags or a partially promoted release, including an unlocked tag if lock verification failed. An accepted import may complete after a failed status check. Check the staged digests, destination tags and all lock attributes before trying again. Keep existing version tags. Reconcile the staged artifacts and complete only missing promotions through the same no-overwrite import, then verify locks and digests. If the intended digest cannot be established, use a new approved release commit and alias.

## Local commands after approval

Use a clean checkout of the approved commit, an authenticated Azure CLI, Docker with a Linux amd64 builder, and the repository's reviewed Trivy version. The CI workflow uses the checksum-verified [Trivy installer](../scripts/install-trivy.sh). Use a fresh report directory for each candidate pair.
These operator commands use an interactive Azure CLI subscription context. Both GitHub manual workflows use the tenant-only path above.

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$registryName = '<approved ACR name>'
$registryGroup = '<approved registry resource group>'
$scanDirectory = "TestResults/registry-scans/$([Guid]::NewGuid().ToString('N'))"
pwsh -NoProfile -File scripts/build-images.ps1 -ForPublication
pwsh -NoProfile -File tests/ci/api-container.tests.ps1
pwsh -NoProfile -File scripts/scan-images.ps1 -BackendOnly -Trivy trivy -ReportDirectory $scanDirectory
az acr login --name $registryName
pwsh -NoProfile -File scripts/publish-images.ps1 -RegistryName $registryName -ResourceGroup $registryGroup `
  -ScanReportDirectory $scanDirectory -ReleaseTag v1.2.3
```

Omit `-ReleaseTag` for SHA-only publication. Store the successful receipt in the change record. Populate `RETAILFLOW_API_DIGEST` and `RETAILFLOW_WORKER_DIGEST` with the 64 hex characters after `sha256:` for [Azure workload parameters](../deploy/azure/README.md).

## Retention and audit

Keep tags and manifest locks for active deployments, the previous verified rollback pair, and any releases under an audit or incident hold. Review staging tags older than seven days and retired release pairs older than 90 days as starting points. Check active and inactive app revisions, jobs, release records and rollback references before approving cleanup. ACR Basic has no Premium untagged-manifest retention policy. Use reviewed operator cleanup, with a different identity from the publisher. For disposable staging references, remove only the staging tag where permitted. Untagging a manifest's last reference can compromise digest-based deployments if the manifest is later deleted. Keep the release tags for any retained digest and never weaken a digest lock just to remove a staging reference. [ACR retention guidance](https://learn.microsoft.com/en-us/azure/container-registry/container-registry-retention-policy) · [Tag deletion and untagging](https://learn.microsoft.com/en-us/azure/container-registry/container-registry-delete)

## Verification

The [publication regression tests](../tests/ci/registry-publication.tests.ps1) mock Azure CLI, Docker and HTTPS. They cover tenant-only token acquisition, exact registry verification, OAuth exchange, Docker stdin login, token redaction, tag conflicts, digest mismatches, asynchronous import and lock verification. Effective cloud permissions, same-registry import and lock enforcement remain part of first-publication acceptance.
