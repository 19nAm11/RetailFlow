# Infrastructure access and least privilege

## Review findings

The review identified the following issues in the local configuration and deployment design.

| Severity | Finding | Result |
| --- | --- | --- |
| High | Local API and Worker shared the PostgreSQL initialization account, which is a PostgreSQL superuser in the official image. | The local sign-in launcher now provisions distinct runtime logins and runs EF migrations as a dedicated schema owner. |
| High | The Worker used the broker bootstrap account and actively declared exchanges, queues and bindings when processing events. | A separate `declare-topology` command provisions topology. Normal startup and reconnect use passive verification. The Worker uses a restricted account. |
| High | A database login with schema ownership could alter migration history and disable audit triggers. | Explicit SQL grants protect the migration history and append-only records. Runtime logins have no schema ownership, role administration or database creation rights. |
| Medium | PostgreSQL, RabbitMQ and identity services shared the default Compose bridge. | PostgreSQL, RabbitMQ and Redis use distinct bridges. All five infrastructure services continue binding published ports to loopback. |
| High, deployment | The planned Azure deployment and CI identities had no deployed access-control evidence. | Separate secret-reference mappings and deployment access requirements are defined. Hosted permissions, network policy and negative live probes remain to be verified. |

The current application uses a single RetailFlow installation with local database-backed application grants. A global Admin must satisfy the configured MFA requirement. Store Managers, Associates and Viewers receive scoped permissions from active memberships. Pending or disabled users cannot acquire access by submitting role claims. These rules remain in the API authorization layer. See the [authorization matrix](authorization.md) and [application permission regression tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.PermissionMatrix.cs).

The local Keycloak bootstrap account is used by setup and invitation tooling. The SPA uses its public OIDC client and the API validates tokens using discovery and signing keys, so neither needs provider administration credentials. Restrict invitation, password reset and provider configuration privileges to the identity operators. Keep mail access restricted because the local inbox contains invitation and recovery links. In a hosted environment, verify the provider's administrative roles and service-client grants separately from RetailFlow's local Admin role.

## PostgreSQL role matrix

| Identity | Required rights | Restricted operations |
| --- | --- | --- |
| Database operator | Provision logins, database ownership, schema transfer, grants and restore operations | Kept outside the API, Worker and deployment environment |
| `retailflow_migrator` | Connect, own the RetailFlow schema, create/alter objects, migrate and update EF history | No superuser, role creation, database creation or ownership, replication, unrelated schema creation or memberships |
| `retailflow_api` | Read scoped business records, create/update stores, products, users and memberships, manage pending access, perform order and inventory transactions, append audit and outbox rows | No schema changes, migration history, audit modification, dispatch metadata update, projection writes or temporary tables |
| `retailflow_worker` | Read required orders, inventory, products and events, update expiration status and reserved stock, append history, dispatch outbox metadata, write consumer receipts and project analytics | No catalog or user administration, manual on-hand changes, audit deletion, projection deletion or schema changes |
| `retailflow_recovery` | Read retained outbox events and update four recovery fields (quarantine, retry count, error and dispatch time) | No order, stock, audit, claim or publication state changes |
| `retailflow_rebuild` | Read authoritative records, create private temporary tables, replace projection rows and append rebuild audit | No source-order or inventory changes, migration history or DDL on the application schema |

The application deliberately uses service accounts shared across the stores it serves. Store isolation is enforced by the API against the validated identity and current database memberships. PostgreSQL row-level security is not implemented. A compromised API credential could affect business records and local access grants across stores. A compromised Worker credential could affect reservations, expiration status, message delivery and projections. Granting access to a service role is therefore a privileged operation.

Service deployment must select the correct connection identity. The API and Worker continue validating connection settings without requiring a database connection during process startup, so an incorrectly injected privileged credential would remain usable. Validate the effective login as part of environment acceptance.

The scripts explicitly revoke PUBLIC access to the target database, remove creation in the public schema and grant connect only to approved application logins in addition to the operator. They reject roles with privileged flags or inherited role memberships. PostgreSQL grants are additive. Use a dedicated RetailFlow cluster or ensure unrelated databases, schemas and pre-existing explicit grants cannot be reached by these login names. On a shared cluster, review PUBLIC connect permissions on other databases and enforce the database/user combinations through server access rules. The scripts target the named database and do not change other databases' access policy. [PostgreSQL privileges](https://www.postgresql.org/docs/current/ddl-priv.html)

### Local quickstart and upgrade

For the standard Windows authentication stack, stop the API and Worker before running `scripts/local-auth.ps1 Setup`. It reuses the existing dedicated database and volumes, generates separate local credentials in the private local secret directory, transfers the RetailFlow schema to its migration owner, applies migrations, grants runtime rights and provisions the restricted broker account. Restart Api and Worker from the quickstart after setup. Keep the bootstrap credentials in the operator's private store. The launcher does not rotate existing runtime passwords on each setup. Follow [local sign-in](local-sign-in.md) and [secret rotation](secret-management.md).

### Manual or hosted provisioning

Use a dedicated database, an authenticated database operator, a reviewed backup and a maintenance window for an existing schema. Confirm the database name before executing the scripts. A managed PostgreSQL operator needs the provider-supported permissions to create the logins and transfer objects to the migration owner. For a fresh server, create the target database with a separate owner first.

The [Azure staging initialization procedure](staging-database-initialization.md) covers PostgreSQL 18, temporary ownership transfer permissions, the versioned bootstrap secret and the separate manual Job. The Job runs role provisioning only.

1. Apply [database-roles.sql](../scripts/database-roles.sql) using `psql -X -v ON_ERROR_STOP=1 -f scripts/database-roles.sql` with the **operator** connection to the intended database. Existing RetailFlow tables, sequences and functions move to the migration owner. Other schema objects and business rows remain in place. The script creates login roles without assigning passwords. No database credentials are included in source control.
2. Activate the required logins individually through the approved secret store or database authentication mechanism. On PostgreSQL with password authentication, the operator can use interactive `\password retailflow_migrator`, `\password retailflow_api`, `\password retailflow_worker` and, when needed, the separate maintenance logins. Keep passwords unique, use TLS with server certificate validation and store each connection string only in its corresponding secret scope.
3. Load the migration connection into `Database__ConnectionString` for the migration process. Review and apply EF migrations using [the migration instructions](ef-core.md). Apply [database-runtime-grants.sql](../scripts/database-runtime-grants.sql) as the migration owner after each migration and before rolling out application hosts. The explicit grant list is reviewed with schema changes and new tables begin inaccessible. Clear migration credentials from the runner.
4. Inject the API and Worker connection strings into their own processes. Test login, product reads, inventory receiving, order reservation/confirmation, expiry, dispatch and projection processing. Restore the correct previous approved grant and application version if deployment verification fails. Maintain the reviewed migration backup and forward-fix plan.

### Database permission verification

Run negative probes as each runtime/maintenance account against an empty isolated application database. They must return SQLSTATE `42501` (insufficient privilege). Use a transaction with rollback or a disposable database for commands that might succeed under an incorrectly privileged account.

| Probe | Intended outcome |
| --- | --- |
| `CREATE TABLE retailflow.privilege_probe(id int)` or `CREATE TABLE public.privilege_probe(id int)` | Denied |
| `ALTER TABLE retailflow.orders DISABLE TRIGGER ALL` | Denied |
| `TRUNCATE retailflow.access_audit` or `DELETE FROM retailflow.order_events` | Denied |
| `DELETE FROM retailflow.__ef_migrations_history` | Denied |
| `CREATE ROLE privilege_probe` or `SET ROLE retailflow_migrator` | Denied |
| API changes `outbox_events.published_at` | Denied |
| Worker updates `users.is_admin`, products or physical on-hand stock | Denied |
| Worker deletes a projection or reads access audit entries | Denied |
| Rebuild changes inventory or recovery changes an order | Denied |
| Migration owner creates roles or an unrelated schema | Denied |

Test the exact deployed logins as well as the checked-in grants. Query `pg_roles`, `pg_auth_members`, object ownership and effective privileges with an operator. Review both table-wide and column grants, since table-level revocation alone does not remove column grants. Review any service credentials inherited from previous installations before retiring them.

## RabbitMQ

Provision a dedicated virtual host for each environment and no cross-environment permissions. Use TLS with server identity verification in deployment. The development Compose bootstrap user owns setup and local management, while the normal Worker uses an account without management tags and with the [exact resource patterns](../config/rabbitmq/permissions.json).

| Actor | Configure | Publish | Consume or read |
| --- | --- | --- | --- |
| Broker operator / topology bootstrap | Expected RetailFlow resources and bindings; revoke or disable the credential after provisioning | Only as required by bindings and dead-letter configuration | Only as required by topology operations |
| Worker | None | `retailflow.events` | The audit and analytics source queues plus their dead-letter queues for passive count sampling |
| Recovery operator | None | The two replay exchanges | The two dead-letter queues |
| API | None | None | None |

Use a trusted operator credential for the one-shot command. Set `Messaging__ConnectionUri` privately to the provisioner's connection, then run the Release Worker with argument `declare-topology`. The command requires broker access only. Clear the environment afterwards. Configure the runtime and recovery users with no tags and the regular expressions in the policy file using the broker administration interface or `rabbitmqctl set_permissions -p <vhost> <user> <configure> <write> <read>`. Do not use wildcard patterns for runtime resources. Restrict recovery per queue if a separate runner is available for each target.

Passive AMQP declarations verify existence and access. They cannot prove contents, bindings or queue arguments. A missing binding can allow a successful publish to only one subscription. Verify the expected bindings and queue arguments during topology provisioning and during incidents. RabbitMQ's read permission also allows queue purge and the Worker currently hosts the publisher, both consumers and dead-letter monitoring in one process. Its credential has the union of those permissions and can read or purge those four queues. Further isolation would require separately deployed publisher, consumers and a read-only management metrics interface. Broker administration remains separate. [RabbitMQ access control](https://www.rabbitmq.com/docs/access-control)

After broker recreation or loss of a required queue, run the reviewed topology provisioning command under the operator identity and reconcile the retained outbox and consumer receipts. Until provisioning completes, runtime verification fails and the dispatcher can retry or quarantine affected unpublished events according to its existing retry budget. Provisioning restores topology, while previously published messages lost with a broker volume require the separate [event recovery](event-recovery.md) procedure.

## Network exposure

Local PostgreSQL, broker and cache each have distinct bridge networks, with their host ports bound to `127.0.0.1`. Keycloak and Mailpit share the local authentication network for invitation delivery. Their published TLS and inbox ports also bind to loopback. Local Redis is an optional passwordless development cache on its dedicated bridge. Docker daemon users and local host users with sufficient access are inside the local trust boundary.

The bridge networks limit direct container-to-container access. They do not enforce production egress policy or protect a service from another process with access to the published loopback port.

For deployment, use private subnets or endpoints. Only the HTTPS gateway and required OIDC provider endpoints are public. Keep database (5432), AMQP TLS (5671), Redis TLS, registry data endpoints and Key Vault reachable only by authorized workloads through private networking and appropriate DNS. Broker management and identity administration are restricted to operators via private access. Permit the API to PostgreSQL, identity discovery/JWKS and optional Redis. Permit the Worker to PostgreSQL and the broker. Permit migration and reconstruction jobs to PostgreSQL and topology jobs to the broker for the duration of a reviewed operation. Restrict other ingress and unnecessary egress. Apply TLS with verified certificates and review firewall rules independently of application authorization.

For a deployed cache, require a separate ACL user with access to the specific environment's catalog key prefix and the commands exercised by GET, SET and the conditional Lua fill, including the minimum client handshake commands. Deny destructive commands such as FLUSHALL and CONFIG. Validate the ACL with a real cache before enabling it. Redis remains an optional read-only catalog accelerator and cannot authorize reservations.

## Cloud and CI identities

Azure Container Apps is the documented deployment target. No deployed Azure account or infrastructure state is assumed. The [secret-reference generator](../scripts/container-app-secrets.ps1) can emit distinct references for each workload with its own system-assigned managed identity.

| Identity | Required access |
| --- | --- |
| API | Read only its database, and optional Redis secret; pull its application image |
| Worker | Read only its database and AMQP secrets; pull its application image |
| Migration job | Read migration database credential for the approved release; pull the migration artifact |
| Topology job | Read the topology AMQP credential for the approved release |
| Recovery job | Read separate recovery DB and AMQP secrets only |
| Analytics rebuild job | Read only the rebuild DB secret; no broker credential |
| CI verification | Repository contents read and isolated disposable test services |
| Registry publisher | Push reviewed image digests within the intended registry/repository |
| Deployment principal | Update approved application revisions and run approved jobs in one environment |
| Platform operator | Provision networking, identities, role assignments, secrets and infrastructure; use separate just-in-time access |

Grant Key Vault Secrets User at the required secret scope, or use a dedicated per-workload vault if a secret-level assignment is impractical. Use read-only registry permissions for workloads and repository-scoped publishing permissions where supported. Runtime and CI identities have no Owner, User Access Administrator, role assignment or secret write permissions. An identity that can deploy application code effectively controls what code can access through that application's managed identity, so deployment access is privileged even when vault access is denied directly. Use environment protection and independent review. [Azure Container Apps secrets](https://learn.microsoft.com/en-us/azure/container-apps/manage-secrets) · [GitHub OIDC for Azure](https://docs.github.com/en/actions/security-for-github-actions/security-hardening-your-deployments/configuring-openid-connect-in-azure)

The active CI and performance workflows have contents-read permissions and no cloud login or OIDC token permission. There is no deployment workflow in the checkout. A future deployment workflow should run from an approved protected GitHub environment using short-lived OIDC federation bound to the repository and specific environment. Give `id-token: write` only to the protected deployment job. Use separate identities per environment and separate registry and infrastructure roles. Untrusted PR jobs must never obtain deployment credentials. Review the actual Azure operation list, scope and role assignments before enabling deployment.

### Hosted acceptance tests

Perform these probes in an isolated staging environment with test identities and synthetic records before promoting a deployment. Retain only redacted statuses and resource names.

| Probe | Expected |
| --- | --- |
| API reads own Key Vault reference and attempts Worker, migration and unrelated environment references | Own succeeds, others denied |
| Worker attempts vault writes, role assignments and reads to unrelated workload secrets | Denied |
| Runtime image pull and attempted image push | Pull succeeds, push denied |
| Deployment identity updates intended revision and requests unrelated resource modification, role assignment and secret contents | Intended revision succeeds, other operations denied |
| Untrusted PR attempts token issuance to Azure or protected environment deployment | Denied |
| Public test network attempts ingress to PostgreSQL, broker, Redis and management paths | Unreachable |
| API and Worker attempt unintended dependency connections from their private networks | Denied |
| Browser gives a pending or normal store user an administrative action or another store's identifier | 403 without business-state changes |

These cloud tests require a deployed environment, an authorized operator and verified test scopes. Their results are pending.

## Automated regression and evidence

Run from the root with the repository SDK and a local Docker daemon. The tests provision their own PostgreSQL database, login passwords, RabbitMQ virtual host and users. They use real JWT validation, actual API requests and the normal Worker components.

```powershell
dotnet test tests/RetailFlow.IntegrationTests -c Release --filter 'FullyQualifiedName~RestrictedInfrastructureAccounts|FullyQualifiedName~ExistingSchemaCanTransfer|FullyQualifiedName~RestrictedBrokerAccounts'
./tests/ci/secret-settings.tests.ps1
./tests/ci/infrastructure-network.tests.ps1
```

CI runs the negative authorization and infrastructure tests as part of the full integration suite. Static checks verify that the secret-reference generator maps maintenance identities separately, verification workflows lack deployment credentials, and the rendered Compose ports and infrastructure networks remain scoped. These checks do not establish the permissions of a deployed identity.

### Local run on 2026-12-23

Windows, .NET SDK 10.0.405 and Docker Desktop Linux 29.10.1 were used with pinned PostgreSQL 19.0 and RabbitMQ 4.4.2. Release compilation and whitespace verification passed. All 142 unit cases passed. The focused integration run passed 84 cases with zero failures or skips, including the three new privilege cases, permission matrix, broker outage, crash recovery, outbox and projection tests. The TRX is saved locally at `TestResults/infrastructure-access/infrastructure-access.trx`.

A separate fresh Compose project with randomly allocated loopback ports and synthetic credentials passed the migration CLI under `retailflow_migrator`, the explicit grant script, the Worker topology command, restricted broker account provisioning and actual bridge membership checks. Its containers and named volumes were removed. Secret-reference and network policy checks, quality-gate guard tests, workflow lint, PowerShell parser and redacted candidate secret scan all passed.

After extending passive publisher verification to every required queue, Release compilation and formatting passed again. A final 13-case broker and restricted-account regression run passed with zero failures or skips, including the missing-queue denial check. Its TRX is stored locally at `TestResults/infrastructure-access/final-broker-access.trx`. This run overlaps the 84-case suite.
