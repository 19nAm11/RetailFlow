# RetailFlow authorization

RetailFlow resolves the verified OIDC issuer and subject to an enabled local account. Current store memberships provide Viewer, Staff Associate, or Staff Manager access. The global Admin grant requires the configured MFA proof. Token role claims do not grant RetailFlow permissions. [OIDC configuration](oidc-authentication.md)

## Permissions matrix

Staff and Viewer access applies to an assigned, active store with an unrevoked membership. The Admin column describes an MFA-assured Admin without a staff assignment. An Admin with an explicit membership also receives that membership's permissions under the same store rules.

| Action | ASP.NET Core policy | Admin with MFA | Staff Manager | Staff Associate | Viewer |
| --- | --- | --- | --- | --- | --- |
| Manage stores and store access | `AdminOnly` | All stores | Denied | Denied | Denied |
| Manage the product catalog | `AdminOnly` | Global catalog | Denied | Denied | Denied |
| Read store catalog, inventory, and orders | `StoreRead` | All stores, including history | Assigned store | Assigned store | Assigned store |
| Adjust inventory | `InventoryWrite` | Requires Manager assignment | Assigned store | Denied | Denied |
| Create orders | `OrderWrite` | Requires Associate or Manager assignment | Assigned store | Assigned store | Denied |
| Confirm or cancel orders | `OrderWrite` | Requires Associate or Manager assignment | Assigned store | Assigned store | Denied |
| Read stock and order summary reports | `StoreRead` | All stores, including history | Assigned store | Assigned store | Assigned store |
| Read inventory movement and audit reports | `InventoryAuditRead` | All stores, including history | Assigned store | Denied | Denied |

`ExternalIdentity` is reserved for the bodyless [invitation endpoint](checkpoint-i-plus/registration-design.md). A valid token alone authorizes no business operation. Pending and disabled users are excluded from application access resolution.

`Authenticated` is the baseline policy for enabled, approved accounts, including accounts without a store assignment. It protects `/api/v1/users/me`. The Admin policy protects account management, store creation and updates, and global product creation, updates, listing, and detail lookup. Analytics dashboards are optional. [REST API contract](api-contract.md#authentication-and-authorization) · [RetailFlow user stories](user-stories.md)

## HTTP permission tests

[PermissionMatrixCoversEveryProtectedOperation](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.PermissionMatrix.cs) runs 14 identities against each of the 40 protected operations. The test checks its request keys against the [operation list](../tests/RetailFlow.IntegrationTests/ApiSurface.cs). [Endpoint discovery](../tests/RetailFlow.IntegrationTests/HealthAndOpenApiTests.cs) compares that list with production registrations and checks the exact policies. A new protected route requires a new matrix case.

The table uses paths under `/api/v1`. Admin has MFA and no store membership. Staff Manager, Staff Associate and Viewer each have one active membership. **Other store** runs each of those three roles with a valid membership only at a different store. **Account** includes an unassigned user and a global Admin without MFA or a store assignment. No matrix identity has an invitation.

| Request | Admin | Manager | Associate | Viewer | Other store | Account |
| --- | --- | --- | --- | --- | --- | --- |
| `POST /users/onboarding` | 403 | 403 | 403 | 403 | 403 | 403 |
| `GET /users/me` | 200 | 200 | 200 | 200 | 200 | 200 |
| `GET /admin/users`, `GET /admin/users/{userId}` | 200 | 403 | 403 | 403 | 403 | 403 |
| `POST /admin/users` | 201 | 403 | 403 | 403 | 403 | 403 |
| `GET /admin/users/{userId}/store-memberships/{storeId}`, `PUT /admin/users/{userId}/store-memberships/{storeId}` | 200 | 403 | 403 | 403 | 403 | 403 |
| `DELETE /admin/users/{userId}/store-memberships/{storeId}` | 204 | 403 | 403 | 403 | 403 | 403 |
| `GET /stores` | 200 all | 200 own | 200 own | 200 own | 200 own | 200 empty |
| `GET /stores/{storeId}` | 200 | 200 | 200 | 200 | 403 | 403 |
| `POST /stores`, `POST /products` | 201 | 403 | 403 | 403 | 403 | 403 |
| `PATCH /stores/{storeId}`, `PATCH /products/{productId}` | 200 | 403 | 403 | 403 | 403 | 403 |
| `GET /products`, `GET /products/{productId}` | 200 | 403 | 403 | 403 | 403 | 403 |
| `GET /stores/{storeId}/products`, `GET /stores/{storeId}/products/{productId}` | 200 | 200 | 200 | 200 | 403 | 403 |
| `GET /stores/{storeId}/inventory`, `GET /stores/{storeId}/inventory/{productId}`, `GET /inventory/{storeId}/{productId}` | 200 | 200 | 200 | 200 | 403 | 403 |
| `GET /inventory/low-stock`, `GET /inventory/replenishment` | 200 | 200 | 200 | 200 | 403 | 403 |
| `GET /inventory/movements`, `GET /stores/{storeId}/inventory-movements/{movementId}` | 200 | 200 | 403 | 403 | 403 | 403 |
| `PATCH /inventory/{storeId}/{productId}/reorder-threshold` | 403 | 204 | 403 | 403 | 403 | 403 |
| `POST /inventory/adjustments` for receipts and corrections | 403 | 201 | 403 | 403 | 403 | 403 |
| `GET /orders` with a store filter, `GET /stores/{storeId}/orders/{orderId}` | 200 | 200 | 200 | 200 | 403 | 403 |
| `GET /orders/{id}`, `GET /orders/{id}/events` | 200 | 200 | 200 | 200 | 404 | 404 |
| `POST /orders` | 403 | 201 | 201 | 403 | 403 | 403 |
| `POST /orders/{id}/confirm`, `POST /orders/{id}/cancel` | 403 | 200 | 200 | 403 | 404 | 404 |
| `POST /analytics/orders/summary`, `GET /analytics/operations`, `GET /analytics/sales`, `GET /analytics/top-products`, `GET /analytics/daily-orders`, `GET /analytics/daily-sales` | 200 | 200 | 200 | 200 | 403 | 403 |

The other five identities have the same expected status across the table.

| Identity | Expected response on all 40 operations |
| --- | --- |
| Missing token | `401 authentication-required` with Bearer challenge |
| Signed token for a different audience, backed by an Admin with a Manager grant | `401 authentication-required` with Bearer challenge |
| Disabled Admin with MFA and a Manager grant | `403 forbidden` |
| Unknown subject without an invitation | `403 forbidden` |
| Pending user without an invitation claim | `403 forbidden` |

The membership PUT updates another account's existing grant. A PUT targeting the authenticated Admin's own local user ID returns `403` for every role, including a previous grant that has been revoked. A different MFA-authorized Admin must grant or change that assignment. Existing assignments and revocation behavior are unchanged. [Creation tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.SuccessContracts.cs) separately require `201` on first grant. [Invitation tests](../tests/RetailFlow.IntegrationTests/UserProvisioningTests.cs) enable the invitation client and check allowed onboarding, disabled invitees, incomplete claims and attempted privilege assignment. [JWT tests](../tests/RetailFlow.IntegrationTests/JwtAuthenticationTests.cs) cover additional token faults.

### Isolation and denial checks

- Each identity runs in a separate migrated PostgreSQL database. The [test host](../tests/RetailFlow.IntegrationTests/PostgreSqlApiFactory.cs) uses the production environment and replaces OIDC discovery and public-key transport with a local backchannel. A per-test RSA key signs fixture JWTs. Real JWT validation, named policies, resource checks and database grant resolution remain enabled. All signed identities carry a provider Admin role claim to detect accidental trust in that claim. Only four separate policy probe tests register the test-only endpoint filter.
- Both stores contain committed reservations. The tests use real order and movement IDs and valid command bodies. For lists without a store filter, the returned store set must match current visibility. Profile permissions must correspond to the caller's actual role. All six reports reject mixed authorized and unauthorized store selections.
- An order outside the caller's visibility returns `404` on direct lookup, event history and lifecycle actions. This avoids disclosing its existence. A foreign order ID under an accessible parent also returns `404`. A caller who can see an order but lacks write access receives `403` on confirm and cancel.
- Denials must return only the standard Problem Details fields and omit resource locations and replay headers. The tests compare PostgreSQL snapshots before and after denied requests, including account and membership state, access audits, stores, products, stock, movements, orders, reservations, events, idempotency and outbox rows. Approved changes run afterward.

### Endpoint review, 23 December 2026

The [operation inventory](../tests/RetailFlow.IntegrationTests/ApiSurface.cs) covers 40 protected operations and four health routes. The previous single-role matrix missed one case. An MFA-authorized Admin could use membership PUT on their own account to acquire operational write permissions. Before the fix, the first grant returned `201` and both Viewer promotion and revoked membership reactivation returned `200`. [UserEndpoints](../src/RetailFlow.Api/Users/UserEndpoints.cs) now compares the authorized local actor ID with the route target before calling the directory. The [regression tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.StoreBoundaries.cs) check denial without changes to PostgreSQL, separate approval with an audit record and subsequent access using the existing token.

| Reviewed input | Enforcement |
| --- | --- |
| Onboarding and profile | Validated issuer and subject select the account. Invitations can create a pending account. No request can set global Admin. |
| User and membership administration, global products, store changes | Local Admin and MFA on every operation. Membership PUT accepts only a role. Provisioning validates initial store IDs for the new account. |
| Store discovery, orders without a store filter | Visible stores constrain rows before pagination. Each request uses current account and membership state. |
| Inventory, catalog and nested resources | Route store policies apply before reads and cache access. Products are shared master data. Balances, movements and orders use the selected store, including when the same SKU exists elsewhere. |
| Order creation and adjustments | Reauthorize the body store for the specific write before any replay, reservation or stock change. The server supplies the actor ID. |
| Order ID, events and terminal actions | Resolve visibility from the stored order. Check write access at its owning store for confirmation and cancellation. Legacy query hints cannot override that store. |
| Movement history, low stock, replenishment, reports | Check the query store for the operation. All stores in analytics query lists and the order summary body must be authorized. A mixed selection fails as a whole. |
| Health and documentation | Two liveness paths, two peer-restricted readiness paths and Development-only loopback OpenAPI. None returns business data. |

No cross-store disclosure was reproduced. The mixed-role tests downgrade a Manager to Viewer and then revoke one store while preserving Manager access elsewhere. They check order replays, hidden child IDs, stock alerts, reservation counts and continued access to the retained store. Authorization takes effect on the next request. These tests do not guarantee cancellation of in-flight transactions or provider token revocation. Verify gateway and identity-provider controls separately.

The local Release build and whitespace verification passed. The selected integration runs in `TestResults/access-review/regression.trx` and `additional.trx` passed 190 and 14 cases respectively, with five shared cases, 199 distinct passes, zero failures and zero skips. These include the endpoint inventory, all 14 permission matrix identities and the five new boundary cases. The earlier `before.trx` contains the three expected failures that demonstrated self-assignment.

### Existing deployments

The guard affects future requests. It leaves existing grants intact. An authorized operator can review earlier successful self-assignments with this read-only query. Compare each result with current memberships and later approvals or revocations before taking action. The query does not identify changes made outside the audited workflow.

```sql
SELECT target_user_id, store_id, action, occurred_at
FROM retailflow.access_audit
WHERE actor_user_id = target_user_id
  AND outcome = 'succeeded'
  AND action IN ('membership.grant', 'membership.update', 'membership.reactivate')
ORDER BY occurred_at DESC;
```

## Applying policies to routes

Use named policies from `AccessPolicies` at endpoint or route-group registration. The handler resolves current grants using the authenticated identity. A store ID from a route, query or body selects a requested resource. The API checks the selected stores against persisted grants. Direct order actions resolve the store from a visible order before checking write permission. A failed authentication returns `401`. An authenticated request that fails the policy returns `403`. [ASP.NET Core authorization policies](https://learn.microsoft.com/en-us/aspnet/core/security/authorization/policies?view=aspnetcore-10.0)

The store directory and store detail query the same visible store set for the authenticated actor. An MFA-authorized Admin can see all stores and receives `404` for a missing store. Staff and Viewers receive `403` for a store outside their visible set, including an unknown ID. Inventory detail and order detail use the authorized store ID from the policy handler. A child ID submitted under a different, authorized store returns the same `404` as an unknown child ID.

`POST /api/v1/analytics/orders/summary` checks every store ID in its request body under `StoreRead` before running the aggregate query. One inaccessible or unknown store produces `403` for the entire request. The query uses only the authorized store set. The API reads current memberships for each request, so revocation and store deactivation apply to the next request. [ASP.NET Core resource-based authorization](https://learn.microsoft.com/en-us/aspnet/core/security/authorization/resource-based?view=aspnetcore-10.0)

When wiring store-scoped commands, attach `OrderWrite` or `InventoryWrite` and use the authorized store and actor IDs. Order creation and inventory adjustments take a store ID in the command body. Both require resource authorization before writing. Bind child lookups to the authorized store before any mutation or idempotent replay.

Run the authorization tests with [disposable PostgreSQL](ef-core.md#postgresql-tests). The tests use signed fixture access tokens, the real HTTP authorization pipeline, and persisted users, memberships, orders, and inventory. They cover every role, the Admin MFA check, valid cross-store IDs, mixed-store report bodies, revoked memberships, and disabled stores and accounts.

```powershell
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj --filter 'FullyQualifiedName~AccessPolicyTests|FullyQualifiedName~HealthAndOpenApiTests|FullyQualifiedName~JwtAuthenticationTests|FullyQualifiedName~UserProvisioningTests'
```
