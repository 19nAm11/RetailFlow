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

Both manual publishers sign in with `allow-no-subscriptions: true` and omit the Azure Login `subscription-id` input. The pinned action would otherwise try to select the subscription during login. Keep `AZURE_SUBSCRIPTION_ID` configured in `registry-publication` as the explicit staging registry target for the publisher script. The publisher checks the full registry resource ID with a read-only ARM request, rejects enabled admin credentials, then refreshes CLI subscription discovery. It selects the approved subscription only if the CLI lists it as enabled. The existing ACR CLI import path still requires that context. [Pinned Azure Login CLI implementation](https://github.com/Azure/login/blob/dd104cccd42cbd608de2c6d3d0c5822097a29b4e/src/Cli/AzureCliLogin.ts)

`az acr login` looks up the registry through ARM before exchanging the Entra token for a registry token. The metadata action is `Microsoft.ContainerRegistry/registries/read` at `/subscriptions/<staging-subscription-id>/resourceGroups/rg-retailflow-staging/providers/Microsoft.ContainerRegistry/registries/rfdemockmuhabte5aqa`. The existing **Container Registry Data Importer and Data Reader** assignment already includes this action and `Microsoft.ContainerRegistry/registries/importImage/action`. A new assignment is unnecessary when the two approved registry-scoped roles are effective. [Azure CLI ACR authentication implementation](https://github.com/Azure/azure-cli/blob/dev/src/azure-cli/azure/cli/command_modules/acr/_docker_utils.py) · [Built-in ACR role definition](https://learn.microsoft.com/en-us/azure/role-based-access-control/built-in-roles/containers#container-registry-data-importer-and-data-reader)

An ARM metadata denial is an effective-access issue. Check the configured client, tenant, subscription and the two assignments at the registry resource. If the metadata read succeeds but the expected subscription remains absent, publication stops before Docker login or image upload. Treat that as a CLI discovery issue. Review the runner's CLI version and tenant context before retrying. Leave subscription-scoped RBAC and ACR admin access unchanged.

## How immutable publication works

1. The build requires a clean checkout and archives the selected Git commit as the build context. Untracked and ignored workstation files stay outside the archive. Both candidates carry the same `org.opencontainers.image.revision` label.
   In the two manual workflows, a build job without Azure permissions scans source and images and uploads a two-day artifact. A separate publish job checks out the same dispatch SHA. It downloads the named artifact from that run and verifies its manifest against the build job's SHA-256 output, then checks the image archive and every scan evidence file against that manifest. The publisher runs no container from the downloaded artifact. Only the publisher requests an Azure token. Receipts record the approval mode and artifact manifest digest.
2. The publisher checks the label, platform, and scanned image ID for both candidates. It checks both repositories for the requested commit tag and optional release alias before uploading anything. Any existing destination is a conflict, even if a prior upload used the same commit.
3. Docker only pushes unique `stage-…` tags. The publisher compares the returned push digest with registry metadata, then uses ACR's server-side import from that digest to each destination. It uses the default no-overwrite mode. A concurrent claim to a destination causes the import to fail. The workflow serializes publication attempts, and the registry check still protects concurrent claims made outside the workflow. [ACR import options](https://learn.microsoft.com/en-us/cli/azure/acr#az-acr-import)
4. The publisher locks each version tag and its manifest against write and delete and verifies the locks. Keep the resulting JSON receipt together with release evidence. It includes the Git SHA and both registry digests. Azure still allows authorized administrators to change locks. Use a logged, reviewed break-glass process for lock changes. [ACR tag and manifest locks](https://learn.microsoft.com/en-us/azure/container-registry/container-registry-image-lock)

The two repositories do not publish in a single transaction. A failed run may leave staging tags or a partially promoted release. Check the logged staged digests and registry attributes before trying again. Keep existing version tags. Have a reviewer reconcile the staged pair and complete only missing promotions through the same no-overwrite import, then verify locks and both digests. If the intended digest cannot be established, use a new approved release commit and alias. Deploy a pair only after both digests and locks have been verified.

## Local commands after approval

Use a clean checkout of the approved commit, an authenticated Azure CLI, Docker with a Linux amd64 builder, and the repository's reviewed Trivy version. The CI workflow uses the checksum-verified [Trivy installer](../scripts/install-trivy.sh). Use a fresh report directory for each candidate pair.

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

Both Linux amd64 images built from a disposable Git fixture and carried its full commit label. A deliberately invalid ignored file stayed outside the image build context. The normal candidate build and both existing runtime smoke checks passed. The [publication regression tests](../tests/ci/registry-publication.tests.ps1) exercised the publisher with simulated registry responses, including an existing commit or release alias, a concurrent claim, and a staged digest mismatch. The pinned action and advisory checks passed. No live ACR sign-in or publication was performed. Registry permissions, same-registry import and lock enforcement remain part of first-publication acceptance.
