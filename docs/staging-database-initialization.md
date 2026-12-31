# Initialize the staging PostgreSQL roles

This procedure targets the existing West US 3 environment in `rg-retailflow-staging`. The initializer runs the repository's role and ownership transaction once against `retailflow`. The existing migration image runs under `retailflow_migrator` in a separate release step. The initializer does not run migrations, apply table grants or assign passwords.

## PostgreSQL permissions

The Azure Flexible Server administrator belongs to `azure_pg_admin`. Microsoft retains superuser access. Confirm `rf_pg_operator` has `CREATEROLE`, effective ownership of `retailflow`, and ownership or effective owner privileges on the existing `public` schema and any RetailFlow objects being transferred. Check these from an approved private runner before starting the Job. Provisioning via an ARM database resource alone does not establish SQL ownership for the operator. [Azure access management](https://learn.microsoft.com/en-us/azure/postgresql/security/security-access-control)

PostgreSQL requires the operator to be able to `SET ROLE` to the target owner. A non-superuser role creator gets `ADMIN` for a new role, without automatic `SET` or inheritance. The transaction temporarily grants only `SET` to the current operator when needed and removes that grant before commit. Existing administrator grants are preserved. For an existing operator-owned schema, the transaction enables the migration role to own tables, sequences and routines in that schema, and temporarily grants database `CREATE` only for `ALTER SCHEMA OWNER`. Owned sequences follow their tables. Database ownership stays with the operator. After commit the five logins have `CONNECT`, and only the rebuild role among them has `TEMPORARY`. The transaction verifies effective database privileges and fails if revoking `PUBLIC` access leaves privileges in place. Runtime roles receive schema access and gain table rights later from the reviewed migration process. [Role memberships](https://www.postgresql.org/docs/18/role-membership.html) · [CREATE SCHEMA](https://www.postgresql.org/docs/18/sql-createschema.html) · [ALTER SCHEMA](https://www.postgresql.org/docs/18/sql-alterschema.html) · [ALTER TABLE](https://www.postgresql.org/docs/18/sql-altertable.html)

For drifted databases, stop on a different database owner, an object owned by another principal, an unexpected role membership, or a managed-service permission error. Have the actual owner and Azure PostgreSQL operator review the specific object and use the provider-supported ownership process before retrying. Keep Microsoft-managed roles, unrelated objects and existing application credentials intact. A reviewed backup and maintenance window are required for transferring an existing application schema. The advisory lock also fences the migration runner. Keep application writers stopped during maintenance.

## 1. Validate locally

```powershell
./tests/ci/database-init-infra.tests.ps1 -Bicep bicep
./scripts/check-dependencies.ps1
./tests/ci/database-init.tests.ps1 -OpenSsl openssl
```

These commands compile Bicep and exercise the initializer against a disposable PostgreSQL 18.7 container with a non-superuser database owner and real TLS. The unset-password case checks the container's failure behavior when the secret is unavailable. Managed secret resolution and Azure-specific ownership remain operator checks.

In the local rehearsal, an empty database initialized successfully and a repeat left the same ownership and privileges. A second pair of runs transferred and then retained an operator-owned schema, a table and its sequence, a view and a function. The existing row remained intact. Missing credentials, wrong password, mismatched TLS hostname and an unexpected `CREATEROLE` flag all caused failure. A separate superuser invocation verified the existing local role-provisioning path. Re-scan the reviewed release digest before publication.

## 2. Run the read-only Azure preflight

These commands are for a later approved operator session. Run with PowerShell 7.3+, Azure CLI and the Container Apps extension. The templates add a private endpoint and DNS zone group, a dedicated identity and two narrow RBAC assignments, and a separate manual Job. They do not redeploy foundation resources. Use scoped network permissions for endpoint creation, subnet join and private DNS zone join, approval rights on the bootstrap vault private endpoint connection, and RBAC assignment write permissions at the ACR and bootstrap secret scopes. The operator deploying the Job also needs permission to write that job and assign the existing user-assigned identity. Use a separate reviewed registry publisher.

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$sub = [guid](Read-Host 'Approved staging subscription ID')
$group = 'rg-retailflow-staging'
$vaultGroup = Read-Host 'Existing bootstrap Key Vault resource group'
$dnsGroup = Read-Host 'Existing private DNS zone resource group'
$vaultName = 'rfstgbootb89b449d'
$zoneName = 'privatelink.vaultcore.azure.net'
$registry = 'rfdemockmuhabte5aqa'
$pgHost = 'rf-demo-pg-ckmuhabte5aqa.postgres.database.azure.com'
$target = @('--subscription', $sub, '--resource-group', $group)

az containerapp env show @target -n rf-demo-aca --query '{region:location,internal:properties.vnetConfiguration.internal,public:properties.publicNetworkAccess}'
az postgres flexible-server show @target -n rf-demo-pg-ckmuhabte5aqa `
    --query '{fqdn:fullyQualifiedDomainName,version:version,admin:administratorLogin,sku:sku.name,public:network.publicNetworkAccess}'
az network vnet subnet show @target --vnet-name rf-demo-vnet -n private-endpoints `
    --query '{id:id,range:addressPrefix,policies:privateEndpointNetworkPolicies}'
az keyvault show --subscription $sub -g $vaultGroup -n $vaultName `
    --query '{rbac:properties.enableRbacAuthorization,public:properties.publicNetworkAccess,connections:properties.privateEndpointConnections[].{endpoint:properties.privateEndpoint.id,status:properties.privateLinkServiceConnectionState.status}}'
az network private-dns link vnet list --subscription $sub -g $dnsGroup -z $zoneName `
    --query '[].{vnet:virtualNetwork.id,state:virtualNetworkLinkState}'
az acr show @target -n $registry --query '{server:loginServer,admin:adminUserEnabled,mode:roleAssignmentMode}'
az acr config authentication-as-arm show -r $registry --subscription $sub
```

Confirm the Key Vault uses Azure RBAC, the DNS zone has the existing staging VNet link, and the private endpoint subnet is `10.85.0.80/28`. The ACR needs classic registry RBAC for `AcrPull` and managed identity authentication. If the registry is configured for repository ABAC, review the repository-scoped authorization design before proceeding. Confirm the configured vault has enough IP space on the endpoint subnet and has no existing endpoint for this intended connection. If it does, reuse the existing private endpoint after separate review. Avoid two records for the same vault. [Container Apps managed identity image pull](https://learn.microsoft.com/en-us/azure/container-apps/managed-identity-image-pull)

### Check SQL ownership from a private runner

Run the SQL preflight only on an existing approved runner inside the staging VNet or on an approved connected private network with access to PostgreSQL DNS and TCP 5432. Use the organization's private operator access path to that runner. The Windows laptop can run the management-plane inspection and What-If. Skip the laptop SQL check when it has no private route. Keep PostgreSQL public access disabled.

Configure the protected libpq service `retailflow-staging-operator` on the runner with host `rf-demo-pg-ckmuhabte5aqa.postgres.database.azure.com`, port `5432`, database `retailflow`, user `rf_pg_operator`, `sslmode=verify-full` and `sslrootcert=system`. Provide the password from the approved credential store through a protected password file accessible only to the runner operator (mode `0600` on Unix). Resolve the FQDN inside the private network and confirm the address matches the approved private address before connecting. Use the FQDN for certificate verification. The SQL runs in a read-only transaction and prints only ownership, role flags and TLS status.

```powershell
psql 'service=retailflow-staging-operator' -X -w -v ON_ERROR_STOP=1 `
    -c 'BEGIN READ ONLY' `
    -c "SELECT current_user, current_database(), pg_get_userbyid(datdba) AS database_owner, pg_has_role(datdba,'USAGE') AS can_act_as_database_owner FROM pg_database WHERE datname = current_database()" `
    -c "SELECT rolcreaterole, rolsuper FROM pg_roles WHERE rolname=current_user" `
    -c "SELECT nspname, nspowner::regrole, pg_has_role(nspowner,'USAGE') AS can_act_as_schema_owner FROM pg_namespace WHERE nspname IN ('public','retailflow')" `
    -c "SELECT relname, relowner::regrole FROM pg_class WHERE relnamespace=to_regnamespace('retailflow') AND relkind IN ('r','p','S','v','m')" `
    -c "SELECT oid::regprocedure, proowner::regrole FROM pg_proc WHERE pronamespace=to_regnamespace('retailflow')" `
    -c "SELECT ssl, version FROM pg_stat_ssl WHERE pid = pg_backend_pid()" `
    -c 'ROLLBACK'
```

## 3. Build and review the initializer

Use the reviewed source revision. The build copies only the Dockerfile, entrypoint, preflight and role SQL. The context records SHA-256 hashes of those inputs. The Dockerfile pins the official PostgreSQL 18 client image by digest and runs as UID/GID 70. Keep build evidence and compare the ACR manifest digest with the push response. The local image ID and registry manifest digest are distinct identifiers.

```powershell
$context = "TestResults/database-init/release-$([guid]::NewGuid())"
./scripts/prepare-database-init.ps1 -OutputDirectory $context
$tag = git rev-parse HEAD
if (git status --porcelain) { throw 'Publish from the reviewed clean revision.' }
$image = "$registry.azurecr.io/retailflow-db-init:$tag"
docker build --platform linux/amd64 --provenance=mode=min `
    --label "org.opencontainers.image.revision=$tag" --iidfile "$context/image.id" --tag $image $context
Get-Content "$context/image.id"
./tests/ci/database-init-image.tests.ps1 -Image $image
$scan = trivy image --image-src docker --scanners vuln,secret --format json $image | Out-String | ConvertFrom-Json
$inventory = @($scan.Results | Where-Object Class -eq 'os-pkgs')
$high = @($scan.Results.Vulnerabilities | Where-Object Severity -in 'HIGH','CRITICAL').Count
$secretMatches = @($scan.Results.Secrets | Where-Object { $null -ne $_ }).Count
if (!$inventory.Count -or $high -or $secretMatches) { throw 'The initialization image failed its release scan.' }
"High/Critical=$high Secret matches=$secretMatches"
```

The pinned PostgreSQL client links `libpq` against MIT Kerberos through GSSAPI, so the image retains `krb5-libs` and pins the CVE-2026-155441 fix at Alpine `1.22.5-r0`. The old published digest included `1.22.4-r0` but contained no `kadmind` executable. The vulnerability affects the Kerberos administration daemon. The initializer invokes `psql` with PostgreSQL TLS `verify-full`, system CA trust and GSS encryption disabled. The offline image test checks the patched package, client libraries and CA bundle, and confirms startup without credentials stops before database access. [CVE record](https://www.cve.org/CVERecord?id=CVE-2026-155441) · [Alpine package](https://pkgs.alpinelinux.org/package/v3.25/main/x86_64/krb5-libs)

The version check fails even if a vulnerability database rates the advisory `UNKNOWN`. In the local December 31, 2026 verification, Trivy 0.77.0 reported the advisory as `UNKNOWN` on the published digest and reported zero vulnerabilities and zero secret matches on the rebuilt image.

### Publish through GitHub Actions after approval

Use [Publish staging database initializer to ACR](../.github/workflows/publish-database-init.yml). It shares the `retailflow-acr-publication` concurrency group with the API and Worker publishers. The job rescans the checked-out commit and rebuilds and scans the image. Keep the local image as rehearsal evidence. The workflow publishes only `retailflow-db-init` to `rfdemockmuhabte5aqa.azurecr.io` under the run's full commit SHA. It verifies the pushed digest, promotes with ACR's no-overwrite import, and verifies write and delete locks on the release tag and manifest. The receipt distinguishes the audited local image ID from the registry digest. [Registry policy](container-registry.md) · [ACR import](https://learn.microsoft.com/en-us/cli/azure/acr#az-acr-import)

Publish the patched initializer from its new reviewed commit on `main`. Use the new registry digest from that run's receipt for any separately approved deployment. Retain the previous digest and its locks.

1. Verify the reported existing `rf-github-registry-publication` identity in West US 2 using the operator's Azure read access. Confirm client ID `207c1e28-5214-4a10-850d-9cd97bf0f855`, the immutable RetailFlow subject for the `registry-publication` environment, and only the staging ACR-scoped `AcrPush` and `Container Registry Data Importer and Data Reader` assignments. Configure the environment variables `AZURE_CLIENT_ID`, `AZURE_TENANT_ID` and `AZURE_SUBSCRIPTION_ID` from the reviewed identity metadata. No new identity or role grants are needed.

```powershell
$identityGroup = Read-Host 'Existing registry publisher identity resource group'
az identity show --subscription $sub -g $identityGroup -n rf-github-registry-publication `
    --query '{location:location,clientId:clientId,principalId:principalId,tenantId:tenantId}' -o json
az identity federated-credential list --subscription $sub -g $identityGroup `
    --identity-name rf-github-registry-publication --query '[].{issuer:issuer,subject:subject,audiences:audiences}' -o json
$principal = az identity show --subscription $sub -g $identityGroup -n rf-github-registry-publication --query principalId -o tsv
az role assignment list --subscription $sub --all --fill-principal-name false `
    --query "[?principalId=='$principal'].{role:roleDefinitionName,scope:scope}" -o table
```

   The publisher uses tenant-only OIDC login and direct HTTPS requests to ARM and ACR. `AZURE_SUBSCRIPTION_ID` identifies the registry target. `AZURE_TENANT_ID` identifies the expected token tenant. If the import or lock verification fails after upload, reconcile the digest, tag and lock state before retrying. [Tenant-only login and ACR access](container-registry.md#tenant-only-login-and-acr-access)

2. Apply the [registry-only solo-maintainer policy](container-registry.md#registry-only-solo-maintainer-policy) if publishing alone. In `registry-publication`, allow only `main`, remove the required-reviewer rule and set the environment variable `RETAILFLOW_REGISTRY_APPROVAL_MODE` to `solo-maintainer`. This allows one maintainer to initiate publication without a second human reviewer. Leave `staging` and `demo` review policies in place. For an independently reviewed release, leave the variable unset and use the independent-review environment settings.
3. After the reviewed workflow is on `main` and its required checks pass, dispatch the workflow from `main`. Verify that GitHub selected the approved merge SHA. The previous local rehearsal SHA is distinct from the publication run's source SHA. The build job has no OIDC permissions. The publisher verifies the image archive and scan evidence using the build job's SHA-256 manifest output before Azure login.

```powershell
$env:RETAILFLOW_REGISTRY_APPROVAL_MODE = gh variable get RETAILFLOW_REGISTRY_APPROVAL_MODE --repo 19nAm11/RetailFlow --env registry-publication
./scripts/test-release-environments.ps1 -Authenticated -Environments registry-publication -SoloMaintainer
gh workflow run publish-database-init.yml --repo 19nAm11/RetailFlow --ref main
gh run list --repo 19nAm11/RetailFlow --workflow publish-database-init.yml --branch main --event workflow_dispatch --limit 5
```

For independent review, omit the variable lookup and `-SoloMaintainer` switch, then approve the job only for the reviewed SHA.

4. After success, download the artifact for the approved run. Check the receipt's source SHA, image reference, digest and sanitized scan evidence. The artifact also contains the scanner version, detailed sanitized scan summary and SHA-256 build input manifest. Use the receipt's digest for the later Job preview.

```powershell
$runId = Read-Host 'Approved initializer publication run ID'
$expectedSha = Read-Host 'Approved main commit SHA'
$artifact = "TestResults/database-init/publication-$runId"
gh run view $runId --repo 19nAm11/RetailFlow --json headSha,headBranch,event,status,conclusion,url
gh run download $runId --repo 19nAm11/RetailFlow --name "database-init-publication-$expectedSha" --dir $artifact
$receipt = Get-ChildItem -LiteralPath $artifact -Recurse -Filter database-init-publication.json |
    Get-Content -Raw | ConvertFrom-Json
$published = $receipt.images[0]
if ($receipt.revision -cne $expectedSha -or $receipt.images.Count -ne 1 -or
    $published.digest -cnotmatch '^sha256:[0-9a-f]{64}$' -or
    $published.reference -cne "$registry.azurecr.io/retailflow-db-init@$($published.digest)" -or
    $published.scanEvidence.highCritical -ne 0 -or $published.scanEvidence.secretMatches -ne 0) {
    throw 'Unexpected publication evidence.'
}
$digest = $published.digest
$digest
```

If a run fails after upload, review registry tags and digest locks before retrying. Preserve any existing release tag. Use the reviewed staged digest and no-overwrite promotion for recovery, or publish a new approved commit.

## 4. Preview and provision temporary access

The endpoint uses the existing `private-endpoints` subnet and existing linked zone. The identity `rf-demo-db-init` receives `AcrPull` on the staging registry and `Key Vault Secrets User` on the named secret only. Azure retrieves the pinned secret version and injects it as `PGPASSWORD`. The container cannot get a managed identity token because the platform binding uses lifecycle `None`. The ARM parameters carry the Key Vault version ID and image digest. Keep the password in the vault.

```powershell
$access = @('--template-file', 'deploy/azure/database-init/access.bicep',
    '--parameters', "bootstrapVaultGroup=$vaultGroup", "vaultDnsGroup=$dnsGroup")
az deployment group what-if @target @access --validation-level ProviderNoRbac --result-format FullResourcePayloads
```

The What-If is a preview. Review that it covers only the temporary identity, scoped assignments, dedicated private endpoint and DNS zone group. Use an Azure CLI version that supports `--validation-level ProviderNoRbac`. This mode checks read access. The operator must verify write permissions separately. [Azure What-If](https://learn.microsoft.com/en-us/azure/azure-resource-manager/bicep/deploy-what-if)

### Provision access after approval

```powershell
az deployment group create @target @access -n rf-staging-db-init-access --output none
az network private-endpoint show @target -n rf-staging-bootstrap-vault-pe `
    --query 'privateLinkServiceConnections[].privateLinkServiceConnectionState.status' -o tsv
az network private-dns record-set a show --subscription $sub -g $dnsGroup -z $zoneName -n $vaultName --query 'aRecords[].ipv4Address'
```

Wait for endpoint approval and role propagation. Resolve the vault hostname from the private runner and compare the address to the private endpoint record. Check the Container Apps environment's DNS and egress path as well.

## 5. Preview and create the manual Job

Run this What-If once the dedicated identity exists, the approved image digest is available in staging ACR, and the private vault route works. From the private runner, use a scoped vault observer who can list version metadata. The command below queries version IDs and enabled status.

```powershell
$versions = az keyvault secret list-versions --subscription $sub --vault-name $vaultName `
    --name retailflow-staging-postgres-bootstrap --query '[].{id:id,enabled:attributes.enabled}' -o json | ConvertFrom-Json
$versions | Format-Table id,enabled
$version = Read-Host 'Reviewed 32-character enabled secret version ID'
if ($version -cnotmatch '^[0-9a-f]{32}$' -or $digest -cnotmatch '^sha256:[0-9a-f]{64}$') {
    throw 'Supply a reviewed image digest and secret version.'
}
$secretUri = "https://$vaultName.vault.azure.net/secrets/retailflow-staging-postgres-bootstrap/$version"
if (@($versions | Where-Object { $_.id -eq $secretUri -and $_.enabled -eq $true }).Count -ne 1) {
    throw 'The approved enabled secret version was not found.'
}
$job = @('--template-file', 'deploy/azure/database-init/job.bicep', '--parameters',
    "bootstrapVaultGroup=$vaultGroup", "imageDigest=$($digest.Substring(7))", "bootstrapSecretVersion=$version")
az deployment group what-if @target @job --validation-level ProviderNoRbac --result-format FullResourcePayloads
```

### Create the Job after approval

```powershell
az deployment group create @target @job -n rf-staging-db-init-job --output none
```

The Job uses the existing private environment, no ingress, one replica, 0.25 CPU, 0.5 GiB, a 120-second timeout and zero retries. Creating the Job does not start it. Bootstrap Vault public access can move to Disabled only after proving the private endpoint works from the environment and checking that the operator and all supported bootstrap and rotation flows can use private access. Review future ARM Key Vault references and template prerequisites separately. The templates leave both vaults' public access settings untouched. [Key Vault private access](https://learn.microsoft.com/en-us/azure/key-vault/general/private-link-service) · [Version-specific Job secret references](https://learn.microsoft.com/en-us/azure/container-apps/manage-secrets#reference-secret-from-key-vault)

## 6. Run live database initialization after change approval

Use a Job operator with read, start and execution read rights on this dedicated Job. Job start permission can include execution overrides. Restrict it to the approved operator and start the declared Job without overrides. Keep the SQL checks below read-only.

```powershell
$execution = az containerapp job start @target -n rf-staging-db-init --query name -o tsv
az containerapp job execution show @target -n rf-staging-db-init --job-execution-name $execution `
    --query '{name:name,status:properties.status,image:properties.template.containers[0].image}' -o json
# Repeat the status query until terminal. Require Succeeded for the exact digest.
psql 'service=retailflow-staging-operator' -X -w -v ON_ERROR_STOP=1 `
    -c "SELECT rolname, rolsuper, rolcreatedb, rolcreaterole, rolreplication, rolbypassrls, rolinherit FROM pg_roles WHERE rolname IN ('retailflow_migrator','retailflow_api','retailflow_worker','retailflow_recovery','retailflow_rebuild') ORDER BY rolname" `
    -c "SELECT nspowner::regrole AS owner FROM pg_namespace WHERE nspname='retailflow'" `
    -c "SELECT relname, relowner::regrole FROM pg_class WHERE relnamespace='retailflow'::regnamespace AND relkind IN ('r','p','S','v','m')" `
    -c "SELECT oid::regprocedure, proowner::regrole FROM pg_proc WHERE pronamespace='retailflow'::regnamespace" `
    -c "SELECT pg_has_role('rf_pg_operator','retailflow_migrator','SET') AS operator_can_set_migrator"
```

On a fresh server require all five roles, no application tables and schema ownership by `retailflow_migrator`. For a reviewed ownership transfer confirm the objects remain and the expected rows match the baseline. A new persistent `SET` or database `CREATE` grant fails acceptance. Setting workload passwords and populating workload secret references is a separate operator action before the later migration job.

## Failure, retry and cleanup

- Private endpoint or missing secret errors may occur during deployment or before the init process starts. Check private DNS, approval, secret enabled/version status, provider events and that the grants use the Job identity. Preserve the failed execution and fix access before retrying. Avoid reading the secret into the shell.
- TLS failures require a correct FQDN, trusted CA chain and private routing. Keep `verify-full` and the system CA store. Ownership, lock or privilege errors abort the role transaction. If a network failure or timeout makes the result uncertain, inspect database state and execution history first, then use the same reviewed digest and version for a deliberate retry.
- Record the digest, input hashes, secret version ID, execution name and SQL verification before cleanup. After separate approval, remove the Job, remove the two exact role assignments, then remove the dedicated identity. Keep the private endpoint if it is the approved ongoing vault path. Otherwise remove only its dedicated DNS zone group and endpoint after confirming dependencies. Preserve the shared zone, its VNet link, both vaults and the database. Rotate the bootstrap password through the approved vault workflow if required by the operator's access policy.

After cleanup approval, capture and review exactly the two assignments before removing anything. The commands omit the endpoint because it can remain as the approved private path to the bootstrap vault.

```powershell
$principal = az identity show @target -n rf-demo-db-init --query principalId -o tsv
if ($principal -notmatch '^[0-9a-f-]{36}$' -or [guid]$principal -eq [guid]::Empty) { throw 'Initialization identity not found.' }
$acrScope = az acr show @target -n $registry --query id -o tsv
$vaultScope = az keyvault show --subscription $sub -g $vaultGroup -n $vaultName --query id -o tsv
$secretScope = "$vaultScope/secrets/retailflow-staging-postgres-bootstrap"
if (!$acrScope -or !$vaultScope) { throw 'Could not resolve both exact resource scopes.' }
$expected = @(
    @{scope=$acrScope; name='AcrPull'; role='7f951dda-4ed3-4680-a7ca-43fe172d538d'}
    @{scope=$secretScope; name='Key Vault Secrets User'; role='4633458b-17de-408a-b874-0445c86b69e6'}
)
$dedicatedAssignments = foreach ($pair in $expected) {
    $found = @(az role assignment list --subscription $sub --scope $pair.scope --include-inherited `
        --fill-principal-name false --fill-role-definition-name false -o json |
        ConvertFrom-Json | Where-Object principalId -EQ $principal)
    if ($found.Count -ne 1 -or $found[0].scope -ne $pair.scope -or
        ($found[0].roleDefinitionId -split '/')[-1] -ne $pair.role -or $found[0].condition -or
        $found[0].id -notmatch ('^' + [regex]::Escape($pair.scope) + '/providers/Microsoft.Authorization/roleAssignments/[0-9a-f-]{36}$')) {
        throw "Missing, duplicate, inherited or unexpected assignment for $($pair.name)."
    }
    $found[0]
}
# Check for unexpected direct assignments elsewhere in the same subscription.
$subscriptionAssignments = @(az role assignment list --subscription $sub --all `
    --fill-principal-name false --fill-role-definition-name false -o json |
    ConvertFrom-Json | Where-Object principalId -EQ $principal)
if ($subscriptionAssignments.Count -ne 2 -or (Compare-Object $dedicatedAssignments.id $subscriptionAssignments.id)) {
    throw 'Assignment inventory differs from the two approved assignments. Stop cleanup.'
}
$dedicatedAssignments | Select-Object id,scope,roleDefinitionId
# After verifying terminal execution state and approving the listed assignments
az containerapp job delete @target -n rf-staging-db-init --yes
foreach ($assignment in $dedicatedAssignments) {
    az role assignment delete --subscription $sub --ids $assignment.id
}
az identity delete @target -n rf-demo-db-init
```

The cleanup operator needs read access to assignments throughout the staging subscription for the inventory check. Insufficient visibility fails the check. The check covers direct assignments to the dedicated principal within the subscription and inherited assignments returned at the two exact scopes.
