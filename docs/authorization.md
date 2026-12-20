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

## Applying policies to routes

Use named policies from `AccessPolicies` at endpoint or route-group registration. The handler resolves current grants using the authenticated identity and the `storeId` route value. It grants store permissions only when that route value identifies an authorized store. Query strings, request bodies, tokens' role claims, and child IDs supply no store scope or grants. A failed authentication returns `401`. An authenticated request that fails the policy returns `403`. [ASP.NET Core authorization policies](https://learn.microsoft.com/en-us/aspnet/core/security/authorization/policies?view=aspnetcore-10.0)

The store directory and store detail query the same visible store set for the authenticated actor. An MFA-authorized Admin can see all stores and receives `404` for a missing store. Staff and Viewers receive `403` for a store outside their visible set, including an unknown ID. Inventory detail and order detail use the authorized store ID from the policy handler. A child ID submitted under a different, authorized store returns the same `404` as an unknown child ID.

`POST /api/v1/analytics/orders/summary` checks every store ID in its request body under `StoreRead` before running the aggregate query. One inaccessible or unknown store produces `403` for the entire request. The query uses only the authorized store set. The API reads current memberships for each request, so revocation and store deactivation apply to the next request. [ASP.NET Core resource-based authorization](https://learn.microsoft.com/en-us/aspnet/core/security/authorization/resource-based?view=aspnetcore-10.0)

When wiring store-scoped commands, attach `OrderWrite` or `InventoryWrite` and use the authorized store and actor IDs. Keep the store ID in the route and omit it from the command DTO. Bind child lookups to the authorized store before any mutation or idempotent replay.

Run the authorization tests with [disposable PostgreSQL](ef-core.md#postgresql-tests). The tests use signed fixture access tokens, the real HTTP authorization pipeline, and persisted users, memberships, orders, and inventory. They cover every role, the Admin MFA check, valid cross-store IDs, mixed-store report bodies, revoked memberships, and disabled stores and accounts.

```powershell
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj --filter 'FullyQualifiedName~AccessPolicyTests'
```
