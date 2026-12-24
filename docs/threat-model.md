# RetailFlow v1.0 threat model

See the [implementation security review](security-review.md) for evidence against TH-01 through TH-11, ranked remediation tasks and open deployment checks.

This is a design review of the planned web UI, ASP.NET Core API, PostgreSQL database, RabbitMQ broker, .NET Worker, and Azure Container Apps deployment. The [requirements](requirements.md), [user stories](user-stories.md), [business rules](business-rules.md), and [non-functional criteria](non-functional-requirements.md) define the expected behavior. The [OIDC setup](oidc-authentication.md) defines provider and session choices. The tests below are proposed release checks.

## Assets and actors

- **Assets** — Stock balances and reservations, order and audit history, account roles and store assignments, service credentials, CI/CD identities, and deployment configuration. Store-scoped data includes its aggregates, counts, and history.
- **Actors** — Unauthenticated internet users, authenticated Viewers, Store Staff with associate or manager permissions, all-store Admins, and the Worker. Consider a compromised account or workload identity, a malicious insider with legitimate permissions, and accidental operator misconfiguration.
- **Authority** — PostgreSQL owns committed business and access state. The browser provides input. The API decides what a user can read or change. The Worker expires rows from PostgreSQL and handles messaging, with broker events treated as inputs to a narrowly scoped consumer.

## Trust boundaries

| Boundary | What crosses it | Required control |
| --- | --- | --- |
| Internet and browser → UI and API | Credentials or session tokens, route and body identifiers, filters, catalog text, and order commands | HTTPS, bounded input, server-side authentication and authorization, safe rendering, and abuse controls. Treat browser-supplied roles, IDs, and store selectors as untrusted. |
| Identity and access administration → API | Account provisioning, role grants, assignments, and revocation | Verify the authenticated identity and resolve current permissions from authoritative access state on protected requests. Audit access changes. |
| API and Worker → PostgreSQL | Inventory and order transactions, access lookups, audit records, and outbox data | Private connectivity, separate least-privilege runtime and migration identities, database constraints, and atomic transactions. |
| Worker publisher → RabbitMQ → consumer | Service credentials and event envelopes with stable event IDs | Private connectivity, separate publisher and consumer permissions, event schema validation, durable deduplication, and acknowledgment after commit. |
| API and Worker → telemetry storage | Structured logs, traces, metrics, and correlation identifiers | Allowlisted fields, secret redaction, restricted access, and a documented retention policy. |
| GitHub Actions → registry and Azure | Deployment identity, build artifacts, release settings, and secret references | Scoped deployment rights, protected release workflow, trusted artifacts, and no production credentials in builds from untrusted changes. |

## API attack surfaces

These are route families to inventory against OpenAPI once the routes exist. Include endpoints that accept object identifiers in paths, queries, and bodies. A private or undocumented route still needs server-side authorization.

| Surface | Main exposure |
| --- | --- |
| Sign-in, sign-out, and session endpoints | Credential guessing, account enumeration, session theft or reuse, and forged browser requests. |
| Store and catalog lookups, inventory, order lists and details, audit history, and optional analytics | Cross-store reads through object identifiers, nested routes, filters, counts, or aggregates. Large queries can exhaust resources. |
| Stock adjustment and order create, confirm, and cancel | Role bypass, unauthorized store changes, over-posting, invalid quantities, concurrent writes, and duplicate submission. Expiry has no public write endpoint. |
| Account, role, and store assignment administration | Privilege escalation, unauthorized provisioning, and stale access after revocation. Controlled catalog and store provisioning also need authenticated, auditable access. |
| Health endpoints, OpenAPI, and diagnostics | Accidental exposure of secrets, dependency details, stack traces, or interactive surfaces intended only for development. |

## Severity and threat register

Severity describes impact before mitigation for a plausible scenario. **Critical** means chain-wide compromise or control of the deployment or database. **High** means unauthorized store access, control of sensitive business actions, or evasion of an inventory invariant. **Medium** means bounded disruption or exposure with smaller immediate impact. A **Low** issue exposes limited information without credentials, protected records, or a state change. Critical and High items are release blockers until their mapped controls pass. Record an owner and disposition for any remaining Medium or Low item.

| ID | Severity | Threat and impact | Recommended mitigation | Tests |
| --- | --- | --- | --- | --- |
| TH-01 | High | Repeated login attempts, account enumeration, or acceptance of an invalid, expired, or revoked session permits impersonation. | Use established ASP.NET Core authentication or a managed identity provider. Apply bounded sign-in throttling with generic failure responses. Define session expiry and revocation. Require MFA for deployed Admin access. | ST-01 |
| TH-02 | High | Browser requests made with a victim's session can perform unauthorized actions. Untrusted catalog text or adjustment reasons can execute if rendered as HTML. | Prefer a same-origin deployment. If using cookies, require `Secure`, `HttpOnly`, appropriate `SameSite`, and antiforgery checks on state changes. With bearer tokens, validate the token's issuer, audience, signature, and lifetime, and keep tokens out of URLs and persistent browser storage. Render user text as text. Use an explicit origin allowlist where CORS is needed. | ST-02 |
| TH-03 | High | A user substitutes an order, store, or SKU identifier or changes a filter to access data from an unassigned store. Aggregates and idempotent responses can disclose the same data. | Scope reads and writes by current role and store assignment, using the resource's actual store. Check child/parent IDs together. Authorize before returning records, counts, conflicts revealing protected state, or replay results. | ST-03 |
| TH-04 | Critical | An associate or Viewer reaches an Admin action, or a removed assignment remains usable. An unauthorized role grant can expose the entire chain. | Enforce explicit policies for each privileged action. Do not rely on UI visibility or stale authorization in a token. Audit access changes with actor, target, outcome, and timestamp. Keep Admin permissions separate from Store Staff write permissions. | ST-01, ST-03, ST-04 |
| TH-05 | High | A client supplies internal fields or invalid quantities, or concurrent stock writes bypass inventory bounds. A legitimate manager can also enter a false correction within permitted bounds. | Accept explicit request fields and derive balances, states, actor, and expiry server-side. Use parameterized data access and atomic database checks. Require an adjustment reason and auditable before/after quantities. Review unusual corrections against physical counts. | ST-05 |
| TH-06 | High | Retries or concurrent duplicate creates reserve stock more than once, or competing terminal actions apply their deltas twice. | Bind one key to each successful actor/create scope with a database uniqueness rule. Compare normalized carts, commit the key with the order, and guard the pending-to-terminal transition transactionally. | ST-06 |
| TH-07 | Medium | Authorized requests with new keys exhaust available stock through repeated reservations. Oversized carts, filters, or concentrated traffic degrade availability. | Bound cart size, body size, and page size. Apply configured request limits to login and mutation traffic. Monitor pending orders by actor and store, and use expiry to release abandoned reservations. Idempotency covers equivalent retries within one key scope. | ST-01, ST-07 |
| TH-08 | High | An overprivileged producer or duplicate delivery can introduce invalid events or repeat downstream processing. | Limit broker access by role and queue. Validate event type and required fields, quarantine invalid messages with bounded retries, and deduplicate durably by event ID before acknowledgment. Inventory mutations remain in authorized database transactions. | ST-08 |
| TH-09 | Critical | Public database or broker exposure, default credentials, a shared privileged identity, or a CI credential leak can bypass application controls. | Use private dependency networking, deployment secret references, separate runtime and migration identities, and scoped CI deployment permissions. Protect environment approvals and scan changes for committed secrets. Verify insecure defaults fail deployment checks. | ST-09 |
| TH-10 | High | Authorization headers, cookies, request bodies, connection strings, or credential-bearing errors reach logs or traces and expose accounts or services. | Allowlist telemetry fields. Exclude secrets, raw headers and bodies, and unnecessary personal data. Use server-generated or validated correlation metadata, restrict collector access, and keep domain audit history separate from operational logs. | ST-10 |
| TH-11 | Low | Public health responses or API documentation reveal route names or dependency topology and aid reconnaissance. If secrets or protected records appear, assess under TH-09 or TH-10. | Keep public health output terse. Protect interactive debugging facilities and restrict detailed dependency diagnostics to authorized operators. Review intentionally exposed OpenAPI content. | ST-11 |

## Security requirements and verification

Use seeded fixtures and test credentials in local or staging environments. Run API checks through the actual authentication and authorization middleware. Verify persistence against PostgreSQL and delivery against RabbitMQ using Testcontainers. Run browser checks with Playwright and verify network exposure and configuration in a release-candidate Azure environment.

| Test | Security requirement | Pass condition and evidence |
| --- | --- | --- |
| ST-01 | Authentication and privileged account protection | Integration tests deny missing, invalid, expired, or revoked credentials on protected operations. Unknown accounts and wrong passwords receive equivalent failure responses. A bounded login-rate test reaches the configured limit and is throttled. An Admin sign-in in deployed staging requires MFA. |
| ST-02 | Browser session protection and safe rendering | Playwright confirms a normal authenticated write succeeds. Under cookie authentication, a cross-origin state-changing request without an antiforgery token is rejected and no state changes. Under bearer authentication, invalid issuer, audience, signature, and expiry are rejected. Text fixtures render as text, and unapproved origins cannot read protected responses. |
| ST-03 | Role and store isolation | For each protected route and method, exercise an allowed role/store and a denied role or store. Use two stores to verify direct and nested IDs, filters, list counts, order mutations, and replay after access revocation. Missing or invalid credentials return `401`. Insufficient privileges or inaccessible explicit store scopes return `403`. Invisible order IDs, events and terminal actions return the same `404` as missing orders. A child outside an authorized parent also returns `404`. Disclose no foreign records or aggregates. Compare database state before and after denied writes. |
| ST-04 | Access administration and audit | Verify that only an MFA-authorized Admin can grant or revoke access. Reject membership PUT targeting the actor. Check the next protected request reflects a change. Verify attempted unauthorized grants preserve prior assignments and successful changes produce the required audit record. |
| ST-05 | Inventory input and mutation integrity | Integration tests reject unknown mutation fields, invalid quantities, and unauthorized adjustments. Run correction and reservation concurrently with real PostgreSQL. Assert non-negative availability, consistent reservations, and atomic balance, order, audit, and event writes. Successful corrections include reason and actor in history. |
| ST-06 | Replay and terminal action safety | Ten concurrent equivalent creates for the same actor, store, and key yield one order, one reservation set, and one event. A changed cart returns `409`. Competing terminal actions and repeated deliveries leave at most one durable effect for the relevant order or event. |
| ST-07 | Bounded resource use | Requests over the configured size, line, page, or rate limits receive a documented client error without committing rejected mutations. Under bounded reservation pressure, verify expired orders release stock and operators can see pending-order and throttling signals. |
| ST-08 | Message boundary and deduplication | Verify publisher and consumer identities cannot access queues outside their role. Publish malformed and duplicate test messages to the designated test queue. Invalid messages cause no business mutation. A repeated valid event produces exactly one durable processing result, including after a restart. |
| ST-09 | Deployment configuration and credentials | Confirm HTTPS access and private database and broker connectivity from the release-candidate network configuration. Test that normal runtime identities cannot run migrations or alter the audit schema. Verify CI secret scanning and that untrusted builds lack production deployment credentials. |
| ST-10 | Safe audit and telemetry | Send synthetic credential canaries through sign-in, invalid requests, and dependency failures. Inspect application, proxy, and Worker logs and traces for zero canary values. Verify approved operators can still trace one order through its outbox event and consumer result. |
| ST-11 | Public endpoint inventory | Compare deployed public routes with the approved OpenAPI and deployment inventory. Check that public probe responses reveal no dependency addresses or stack traces and that debug interfaces are unavailable to ordinary users. |

## Open decisions and residual risk

Record the cloud network layout, the initial rate and size limits, and the telemetry retention period before applying their release checks. An authorized manager can report an incorrect physical count, and an authorized Staff account can temporarily tie up stock with legitimate-looking orders. Audit review, reconciliation, expiry, and monitoring limit or reveal these cases.

The [23 December 2026 security regression review](security-review.md) maps current evidence to every threat and security test. TH-04 has confirmed local access-administration checks. TH-09 has confirmed local runtime privilege and network checks with unresolved deployment controls and development image advisories. The inherent severity ratings and release-blocking criteria remain applicable.

## References

- [OWASP API Security Top 10](https://api-security.owasp.org/editions/2023/en/0x11-t10/)
- [OWASP Logging Cheat Sheet](https://cheatsheetseries.owasp.org/cheatsheets/Logging_Cheat_Sheet.html)
