import {
  ArrowRight,
  ArrowUpRight,
  Database,
  Laptop,
  Network,
  Server,
  Workflow,
  FileCheck,
  Send,
  MailCheck,
} from 'lucide-react';
import { PrimaryCTA, PublicPageContainer } from './PublicLayout';
import site from './public.module.css';
import styles from './details.module.css';

const runtime = [
  [Laptop, 'React client', 'Staff workspace'],
  [Server, 'ASP.NET Core API', 'Access checks and commands'],
  [Database, 'PostgreSQL', 'Orders and stock'],
] as const;
const delivery = [
  [Database, 'PostgreSQL', 'Committed outbox'],
  [Send, 'Worker', 'Lease and publish'],
  [Network, 'RabbitMQ', 'Route and deliver'],
  [MailCheck, 'Worker', 'Audit and analytics consumers'],
  [FileCheck, 'PostgreSQL', 'Receipts and effects'],
] as const;

function Diagram({
  steps,
  caption,
}: {
  steps: typeof runtime | typeof delivery;
  caption: string;
}) {
  return (
    <figure className={styles.diagram}>
      <figcaption>{caption}</figcaption>
      <ol>
        {steps.map(([Icon, name, note], i) => (
          <li key={note}>
            {i > 0 && (
              <ArrowRight
                className={styles.arrow}
                size={18}
                aria-hidden="true"
              />
            )}
            <Icon aria-hidden="true" />
            <strong>{name}</strong>
            {note}
          </li>
        ))}
      </ol>
    </figure>
  );
}

export function Architecture() {
  return (
    <PublicPageContainer>
      <div className={styles.intro}>
        <section className={site.section}>
          <p className={site.kicker}>Engineering architecture</p>
          <h1 tabIndex={-1}>How an order moves through RetailFlow</h1>
          <p className={site.lead}>
            A modular monolith keeps inventory and orders inside one
            transaction. A separate .NET Worker handles expiry and event
            delivery.
          </p>
          <div className={site.actions}>
            <a
              className={site.primary}
              href="https://github.com/19nAm11/RetailFlow"
            >
              View on GitHub <ArrowUpRight size={18} aria-hidden="true" />
            </a>
          </div>
        </section>
      </div>
      <article className={styles.guide}>
        <h2>One source of truth</h2>
        <p>
          The API and Worker share domain rules, application code and an
          infrastructure layer built on EF Core and Npgsql. Access, stores,
          catalog, inventory and orders share PostgreSQL. A single database
          makes atomic changes practical, but schema migrations must stay
          compatible with both hosts.
        </p>
        <Diagram steps={runtime} caption="Request path · reserving an order" />
        <h3>Identity and access</h3>
        <p>
          The browser uses OpenID Connect with authorization code and PKCE. The
          ASP.NET Core API validates bearer tokens, checks the local account and
          enforces store permissions. Global administrator access also requires
          MFA evidence.
        </p>
        <h3>Order idempotency</h3>
        <p>
          The client keeps one key per intended submission. The API scopes it to
          the actor, store and operation, then compares the normalized cart with
          the saved request hash. A matching retry returns the original order
          reference. Reusing the key for a different cart produces a conflict.
        </p>
        <h3>Inventory concurrency control</h3>
        <p>
          PostgreSQL updates each balance only when on-hand stock minus reserved
          stock covers the quantity requested. Competing carts acquire inventory
          locks in product ID order. A busy SKU can make checkouts wait, but a
          stale screen cannot authorize a reservation. Optional Redis caching is
          limited to catalog reads.
        </p>
        <h3>Database transactions</h3>
        <p>
          The order, price snapshots, reservations, movement history and
          transactional outbox entry commit together. If a line fails, the
          transaction rolls back. Confirmation, cancellation and the expiry
          worker lock the order before deciding its outcome, so two competing
          actions cannot both close it.
        </p>
        <h2>After the commit</h2>
        <p>
          An order can commit while the broker is offline. The transactional
          outbox adds storage and operational work in exchange for keeping
          broker availability off the checkout path.
        </p>
        <Diagram
          steps={delivery}
          caption="Asynchronous path · delivering an event"
        />
        <h3>Background workers and RabbitMQ</h3>
        <p>
          The dispatcher claims rows with expiring leases and{' '}
          <code>FOR UPDATE SKIP LOCKED</code>. It publishes with broker
          confirms. Audit and analytics consumers commit their own receipt and
          database effects together before acknowledging delivery. Another loop
          releases overdue reservations directly in PostgreSQL.
        </p>
        <h3>Fault tolerance and recovery</h3>
        <p>
          Delivery follows an at-least-once model. A lost confirmation can
          produce duplicates, and parallel workers can reorder events. Each
          logical consumer recognizes a repeated event ID. Retry limits, outbox
          quarantine and dead-letter queues bound automatic recovery. Exhausted
          retries require operator review. External effects would need their own
          duplicate protection.
        </p>
        <h3>Reporting consistency</h3>
        <p>
          Sales APIs read committed PostgreSQL orders and use historical item
          prices. A new query can see a confirmed sale without waiting for
          RabbitMQ. The separate order analytics projection is eventually
          consistent and can be rebuilt from database records.
        </p>
        <h2>Testing and operations</h2>
        <h3>Automated tests</h3>
        <p>
          Unit tests exercise business rules. Integration tests use disposable
          PostgreSQL and RabbitMQ instances for contention, duplicate delivery
          and broker outage scenarios. Vitest checks frontend behavior and
          Playwright exercises browser flows. Pull request CI runs the .NET
          suite. Browser tests run separately.
        </p>
        <h3>Observability</h3>
        <p>
          Structured logs and correlation IDs help trace a request into
          delivery. Worker metrics track outbox depth and age, retries, failures
          and ready dead letters. An unavailable probe means the backlog is
          unknown. Queue depth alone cannot prove that every consumer finished.
        </p>
        <h3>Local deployment</h3>
        <p>
          Docker Compose runs local dependencies including PostgreSQL and
          RabbitMQ, with optional Redis and a Keycloak setup for local sign-in.
          Vite serves the frontend during development. The API and Worker run as
          separate .NET processes. This describes the development topology.
          Production failover has not been verified.
        </p>
        <div className={site.actions}>
          <PrimaryCTA to="/demo">Explore Live Demo</PrimaryCTA>
          <a
            className={site.secondary}
            href="https://github.com/19nAm11/RetailFlow/blob/main/docs/messaging-reliability.md"
          >
            <Workflow aria-hidden="true" size={18} />
            Failure and recovery matrix
          </a>
        </div>
      </article>
    </PublicPageContainer>
  );
}
