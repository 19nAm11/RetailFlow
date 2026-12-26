# Post-deployment smoke tests

The private staging deployment runs a write smoke test after migration and healthy API and Worker revisions. The job uses only an isolated fictional fixture in `rg-retailflow-staging`. Leave the public demo on the [read-only hosting verification](frontend-deployment.md#verify-the-hosted-release). No automated smoke writes target the public demo or shared business fixtures.

## Fixture and access

- Use an active store with code `RF-SMOKE` and an active catalog product with SKU `RF-SMOKE-STOCK`. Start it with **2 on hand, 0 reserved, and 2 available**. Record both UUIDs in the staging job. Reserve this store and SKU for the smoke job. Exclude the store from business or showcase reporting.
- Supply an existing second staging store UUID outside that identity's scope. Verify it is a real, distinct fixture store during provisioning. The smoke must receive `403` for its catalog.
- Use a dedicated Auth0 client-credentials identity provisioned in RetailFlow as a non-Admin with exactly one `manager` assignment at `RF-SMOKE`. The assignment allows scoped catalog, orders, inventory writes and movement reads. Give the client no Auth0 Management API permissions. Keep the client secret in staging Key Vault.
- Use the `retailflow_smoke` PostgreSQL observer over verified TLS. It needs only the receipt-related column permissions in the [staging pipeline setup](staging-deployment-pipeline.md#smoke-job-identity-and-fixtures). Apply the new `store_id` and movement-link grants before deploying P187 to an already provisioned environment. The observer performs no stock, order or schema writes.
- Update the [staging job definition](../deploy/azure/staging-smoke.bicep) with the approved P187 smoke image digest and fixture UUIDs. It supplies the explicit staging marker and pins HTTPS to the staging environment's private IP. The workload identity and secrets remain scoped to the smoke job.

The test holds a PostgreSQL session advisory lock keyed by store. A second run against the same fixture stops before HTTP mutations. The lock coordinates smoke jobs only. Operators and ordinary API clients do not acquire it. Keep the fixture quiescent and do not run the earlier interactive provisioning smoke against it. [PostgreSQL advisory locks](https://www.postgresql.org/docs/19/functions-admin.html#FUNCTIONS-ADVISORY-LOCKS)

## What a pass requires

| Check | Expected observation |
| --- | --- |
| Health | HTTPS `/health/live` returns `200`. The rollout requires the healthy candidate API revision with the `/health/ready` HTTPS platform probe on port `8081`. A smoke request through private ingress can return `403` for readiness when its peer is outside the probe allowlist. Record that as access control and use the platform readiness result. Any other unsuccessful readiness response fails the smoke. |
| Authentication and catalog | Anonymous account read and an anonymous order probe return `401`. The probe uses a zero quantity so it cannot reserve inventory even if it reaches validation. The scoped machine identity gets `200` for its account, store and exact-SKU catalog read, and `403` for the other store's catalog. |
| Reserve and cancel | A new one-unit reservation changes stock from `2/0/2` to `2/1/1` for on-hand/reserved/available. Cancellation restores `2/0/2`. The order history contains reservation followed by cancellation. |
| Reserve and confirm | A second reservation changes stock to `2/1/1`. Confirmation consumes one unit and releases its hold, leaving `1/0/1`. The order history contains reservation followed by confirmation. |
| Inventory receipt | Receive exactly one unit into the same fixture. Read back the persisted movement and its before/after balances and verify `2/0/2`. Capture the movement ID and server-generated correlation ID. |
| Background events | Within the bounded two-minute polling window, require four published, non-quarantined order events with both audit and analytics receipts. Require the linked `inventory.adjusted` event for the receipt to be published with its audit receipt. The inventory event is routed to audit. |

The run uses separate idempotency keys for the two order intents and prints those keys before creating orders. A stock receipt has no idempotency contract and is sent once. A successful run restores the original balance and leaves two fictional orders and the inventory and messaging audit records. The confirmed order contributes to that fixture store's sales history.

## Run and record evidence

The [staging pipeline](staging-deployment-pipeline.md) runs the job automatically with the reviewed digest after the candidate revisions pass readiness. For a manual rerun, confirm the approved subscription, fixture baseline, and idle job history. Check that the provisioned job image itself is the approved P187 digest before starting. A workflow image override is execution-specific and does not update the default job image.

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$subscription = [guid](Read-Host 'Approved staging subscription ID')
az account set --subscription $subscription
$rg = 'rg-retailflow-staging'
$job = 'rf-demo-staging-smoke'
$app = az containerapp show -g $rg -n rf-demo-api -o json | ConvertFrom-Json
$revision = $app.properties.latestReadyRevisionName
$probe = @($app.properties.template.containers[0].probes | Where-Object type -eq 'Readiness')
if (!$revision -or $revision -ne $app.properties.latestRevisionName -or $probe.Count -ne 1 -or
    $probe[0].httpGet.scheme -ne 'HTTPS' -or $probe[0].httpGet.port -ne 8081 -or
    $probe[0].httpGet.path -ne '/health/ready') { throw 'Wait for the staging API HTTPS readiness probe.' }
az containerapp revision show -g $rg -n rf-demo-api --revision $revision --query '{name:name,healthy:properties.healthState,active:properties.active}' -o table
az containerapp job show -g $rg -n $job --query 'properties.template.containers[0].image' -o tsv
az containerapp job execution list -g $rg -n $job -o table
# After confirming the active revision is Healthy, the image digest is approved, and the job is idle:
$execution = az containerapp job start -g $rg -n $job --query name -o tsv
az containerapp job execution show -g $rg -n $job --job-execution-name $execution --query '{name:name,status:properties.status}' -o table
```

Wait for that execution to report `Succeeded`. Save the revision, execution, start time, cancelled and confirmed order IDs, inventory movement ID, and fixture stock result in the restricted release record. If the job fails, inspect that execution's console logs or the linked Log Analytics workspace. Do not start another run while one is pending or while its outcome is unknown. [Azure job executions](https://learn.microsoft.com/en-us/azure/container-apps/jobs)

## Recover an interrupted run

1. Wait for the exact execution to stop before investigating. Use its printed idempotency keys and order IDs. If create may have committed before the response was received, look up the exact key and fixture store in `retailflow.idempotency_records` with an approved, read-only operator connection. The binding provides `order_id`. Use the restricted operator process for this lookup. The smoke observer needs no idempotency table access.
2. Read the authoritative order. For a known fixture order still reserved, an approved store Manager can cancel it through the API or allow the expiration worker to release the hold. A cancelled or expired order requires no receipt. For a confirmed order, reconcile the fixture balance and the receipt movement before receiving stock.
3. Search for the exact receipt reason `P187 smoke <run-uuid>` in movement history or through a read-only operator query constrained to the fixture store and product, including the latest `on_hand_delta` and server `correlation_id`. A timeout does not establish that the write failed. If that receipt exists, do not send another one. If confirmation committed without a receipt and the fixture remains at `1/0/1`, an authorized operator may receive one unit with a reason referencing the incident. Investigate any other balance or active reservation before writing.
4. For a receipt-only or outbox failure with the expected `2/0/2` balance already restored, repeat only the read-only verification. The [receipt query](../deploy/azure/staging-smoke/receipts.sql) takes psql variables `store`, `cancelled`, `confirmed` and `movement` containing the recorded UUIDs and returns `t` when all evidence is present. Follow the [incident runbook](runbook.md) for quarantined or missing events.
5. Keep audit records, orders, stock movements, and idempotency bindings. Resume smoke only after reconciling the previous run, restoring `2/0/2` and confirming no active fixture reservations. Avoid deleting rows, purging queues or restoring an active database as cleanup.

For reconciliation, supply the recorded UUIDs and exact key as `psql` variables and run only the lookup you need under the approved read-only operator role.

```sql
BEGIN READ ONLY;
SELECT status, order_id FROM retailflow.idempotency_records
WHERE store_id = :'store'::uuid AND actor_user_id = :'actor'::uuid
  AND operation = 'orders.create' AND idempotency_key = :'key';
SELECT id, correlation_id, on_hand_delta, occurred_at FROM retailflow.inventory_movements
WHERE store_id = :'store'::uuid AND product_id = :'product'::uuid
  AND reason = 'P187 smoke ' || :'run';
COMMIT;
```

## Local verification

```powershell
docker build --tag retailflow-staging-smoke:candidate deploy/azure/staging-smoke
pwsh -NoProfile -File tests/ci/post-deployment-smoke.tests.ps1
```

All seven smoke harness cases passed using stub HTTP and disposable PostgreSQL with no published port. The cases cover a complete run, restricted readiness, wrong store, wrong environment, uncertain inventory receipt, overlapping run and missing consumer receipt. Nine focused integration tests passed against the real API, PostgreSQL and RabbitMQ fixtures, including the zero-quantity anonymous probe, stock audit invariants, terminal transitions and broker recovery. The Bicep job and workflow syntax checks and simulated release gates also passed.

The live Azure smoke has not run. An approved staging release is required to verify its identity tenant, private routing and actual deployed workers.
