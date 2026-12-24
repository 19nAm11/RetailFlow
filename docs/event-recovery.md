# Administrative event recovery

Recover one event at a time from a protected maintenance runner. The Worker executable provides a one-shot `recover-event` command. The normal dispatcher and consumers run in a separate Worker process. The command line is the administrative interface.

## 1. Diagnose and choose the source

| State | Action |
| --- | --- |
| Unpublished outbox row with an active claim or scheduled retry | Fix the dependency and let the normal Worker claim the row. Watch publication and receipt metrics. |
| Unpublished, quarantined outbox row | Use the `outbox` target after fixing the cause. If a previous attempt may already have reached RabbitMQ, retain the original event ID and every consumer receipt. |
| Published outbox row with a dead letter | Use `audit` for `retailflow.audit.events.dead-letter` or `analytics` for `retailflow.analytics.orders.dead-letter`. If a copy exists in both queues, review each queue separately. |
| Unknown or altered event, unsupported version, or missing retained outbox row | Leave it in place. Escalate with the event ID and failure classification. Resolve incompatible data through a reviewed migration or reconciliation procedure. |

Start with queue counts and find the error category in the Worker log by event or correlation ID. For a dead letter, confirm that the event is next in the approved queue. In the local management UI, inspect one message with requeue enabled. This can affect ordering. Avoid repeated inspection and keep the message body out of logs, chat, tickets, and shell history. [Queue inspection API](https://www.rabbitmq.com/docs/http-api-reference#post-apiqueuesvhostnameget) · [Messaging metrics](messaging-observability.md)

```powershell
docker compose -p retailflow-local --profile dev exec -T rabbitmq rabbitmqctl -q list_queues -p retailflow name messages_ready messages_unacknowledged
```

In `psql`, use a UUID for `event_id`. A matching consumer receipt means the associated database work already committed. A receipt whose projection is missing calls for a consistency investigation before replay.

```sql
\set event_id '11111111-1111-1111-1111-111111111111'
SELECT event_id, event_type, schema_version, store_id, order_id, occurred_at, attempt_count,
       claimed_at, dispatch_after_at, quarantined_at, last_error_code, published_at
FROM retailflow.outbox_events WHERE event_id = :'event_id'::uuid;

SELECT consumer_name, event_type, schema_version, processed_at, result_code
FROM retailflow.processed_messages WHERE event_id = :'event_id'::uuid ORDER BY consumer_name;
```

## 2. Review and approve the plan

Use an authenticated operator account on the trusted host or protected CI runner. An independent reviewer approves the target environment, queue or outbox, store, event ID, fingerprint, and reason for recovery in the change ticket after the cause has been fixed. Serialize recovery jobs per environment and queue, restrict the apply step to approved operators, and record the planned command and review before enabling credentials. The command checks that the ticket and approval identifiers are present and the approver differs from the local runner account. The protected workflow or second operator verifies the actual approval in the change system.

Load `Database__ConnectionString` and, for broker replay, `Messaging__ConnectionUri` from the maintenance secret store into the command process. Use separate, short-lived credentials. Use the `retailflow_recovery` database login and the restricted broker recovery account from [infrastructure access](infrastructure-access.md#rabbitmq). PostgreSQL inspection and broker replay need only schema usage and read access to the outbox. Grant the outbox recovery identity an additional column-scoped update on `quarantined_at`, `attempt_count`, `last_error_code`, and `dispatch_after_at`. Use a separate operational read role to inspect receipts and projections. The maintenance broker account needs read access to the selected dead-letter queue and write access to its replay exchange. Keep those credentials on the protected runner. [RabbitMQ access control](https://www.rabbitmq.com/docs/access-control)

For example, a broker administrator can scope an **existing** dedicated analytics maintenance account to `retailflow` as follows. Substitute the actual virtual host and account. The Worker or deployment provisioning account must already have declared and bound the replay exchanges.

```powershell
docker compose -p retailflow-local --profile dev exec -T rabbitmq rabbitmqctl set_permissions -p retailflow retailflow_replay_analytics '^$' '^retailflow[.]replay[.]analytics$' '^retailflow[.]analytics[.]orders[.]dead-letter$'
```

Build from the repository root and inspect the authoritative record. Set `$target` to `audit`, `analytics`, or `outbox`. Use the actual event ID in `$eventId`. Inspection reads PostgreSQL and prints only the event metadata and approval fingerprint.

```powershell
dotnet build src/RetailFlow.Worker -c Release
$worker = 'src/RetailFlow.Worker/bin/Release/net10.0/RetailFlow.Worker.dll'
$target = 'analytics'
$eventId = '11111111-1111-1111-1111-111111111111'
dotnet $worker recover-event inspect $target $eventId
```

Save the fingerprint in the change ticket. It binds the target and source location, retained envelope hash, and quarantine timestamp where applicable. Confirm the `Database` and `Broker` fields identify the intended environment before recording approval. The operator account is taken from the local process identity. Once the approval is recorded, use the reviewed fingerprint, ticket and approver values to apply the exact plan.

```powershell
$approvedFingerprint = '<fingerprint copied from the approved ticket>'
$ticketId = 'CHG-1042'
$reviewer = '<approver account from the ticket>'
dotnet $worker recover-event apply $target $eventId $approvedFingerprint $ticketId $reviewer
if ($LASTEXITCODE -ne 0) { throw 'Recovery did not complete. Inspect the ticket, Worker logs and the current source state.' }
```

## 3. Verify the outcome

- **Outbox recovery** conditionally clears the exact quarantine state reviewed in the plan and resets its retry budget. The Worker claims and publishes through its normal confirmed delivery path. Verify `published_at` and consumer receipts, then close the ticket. A stale approval or a row already released causes the command to fail.
- **Dead-letter recovery** checks the head delivery against the retained, published PostgreSQL outbox record. It checks the version-specific required fields and scope, event and correlation IDs, event type, original queue and route, UTC timestamps, and payload equality. A mismatched head is returned to the queue. The command preserves event IDs and body, sends fresh AMQP properties to the single approved consumer's replay exchange, and acknowledges the original only after mandatory routing and a positive broker confirmation. [Dead-letter metadata](https://www.rabbitmq.com/docs/dlx) · [RabbitMQ publisher and consumer acknowledgements](https://www.rabbitmq.com/docs/confirms)
- **Uncertain outcome** can leave both copies in flight. Stop and reconcile the source and target queue, the immutable outbox row and the consumer receipt before asking for another approval. RabbitMQ can make an unsettled source available again. Use the same event ID on every delivery. Never clear receipts or generate a substitute ID to force processing. The unique `(consumer_name, event_id)` receipt is committed with the consumer effect and prevents repeated writes.
- **Traceability** requires the inspected metadata, approved fingerprint, root cause, operator and reviewer identities, timestamps, command output and exit code, original and final queue counts, and verified receipt or projection state. Save them in the change ticket. Structured Worker logs record the start and success or interruption of approved operations and contain the event and correlation IDs. Reserve stdout for the restricted inspection report. Send only the structured diagnostics on stderr to the operational log sink. See [report boundaries](operational-logging.md#audit-and-report-boundaries). Retain the original attempt count and previous failure code from `inspect` before releasing quarantine.

The [PostgreSQL and RabbitMQ integration tests](../tests/RetailFlow.IntegrationTests/OrderAnalyticsProjectionTests.Recovery.cs) compare sales, inventory, movements and receipt state before and after replay. A database probe verifies that a duplicate never attempts to insert the projection again. They also cover a missing effect, an unroutable publish, mismatched payload and approval, and a stale quarantine plan.

Testcontainers provides an isolated broker per case. When using an external RabbitMQ fixture, give the recovery scenarios their own empty test virtual host. Crash tests can leave copies in the analytics queue while verifying the audit consumer.

```powershell
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj -c Release --filter 'FullyQualifiedName~OrderAnalyticsProjectionTests'
```
