import { useState } from 'react';
import {
  ArrowUpRight,
  BarChart3,
  Boxes,
  Check,
  CirclePlay,
  ClipboardList,
  Database,
  Layers,
  PackageCheck,
  ShieldCheck,
  Store,
  Workflow,
} from 'lucide-react';
import { Button } from '@/shared/ui/controls';
import { PrimaryCTA, PublicPageContainer, SecondaryCTA } from './PublicLayout';
import styles from './public.module.css';

const features = [
  [
    Boxes,
    'Inventory control',
    'See what’s on the shelf, what’s reserved and what’s available to sell. Trace every adjustment.',
  ],
  [
    ClipboardList,
    'Order management',
    'Reserve a full cart in one step. Confirm the sale, cancel the hold or let it expire.',
  ],
  [
    BarChart3,
    'Sales analytics',
    'Compare confirmed sales, daily orders and top products across the stores you manage.',
  ],
  [
    Store,
    'Store directory',
    'Find a location by name, code or city and open its inventory with your assigned permissions.',
  ],
  [
    Layers,
    'Product catalog',
    'Manage SKUs and prices while preserving the original price on every order.',
  ],
  [
    ShieldCheck,
    'Team access',
    'Give viewers, associates and managers the permissions they need at each store.',
  ],
] as const;

function FeatureGrid({ compact = false }: { compact?: boolean }) {
  return (
    <div className={styles.grid}>
      {features
        .slice(0, compact ? 3 : features.length)
        .map(([Icon, title, text]) => (
          <article key={title}>
            <span className={styles.icon}>
              <Icon size={24} aria-hidden="true" />
            </span>
            <h3>{title}</h3>
            <p>{text}</p>
          </article>
        ))}
    </div>
  );
}

function SalesPreview() {
  return (
    <figure
      className={styles.preview}
      aria-label="Illustrative sales dashboard with fictional weekly totals"
    >
      <div className={styles.report}>
        <div className={styles.reportTitle}>
          <span>
            <Store size={18} aria-hidden="true" /> Store overview
          </span>
          <small>Sample data</small>
        </div>
        <div className={styles.metrics}>
          <div>
            Confirmed sales<strong>$24,860</strong>
          </div>
          <div>
            Orders<strong>328</strong>
          </div>
          <div>
            Units sold<strong>914</strong>
          </div>
        </div>
        <div className={styles.chartTitle}>
          Sales trend <span>Last 7 days</span>
        </div>
        <svg viewBox="0 0 440 150" aria-hidden="true" className={styles.chart}>
          <defs>
            <linearGradient id="wash" x1="0" x2="0" y1="0" y2="1">
              <stop stopColor="#7652f6" stopOpacity=".32" />
              <stop offset="1" stopColor="#7652f6" stopOpacity=".01" />
            </linearGradient>
            <path
              id="trend"
              d="M8 121 C38 116 53 76 79 78 S128 104 150 98 S199 35 220 43 S274 88 291 76 S335 37 361 46 S403 30 432 13"
            />
          </defs>
          {[15, 55, 95, 135].map((y) => (
            <path
              key={y}
              d={'M8 ' + y + 'h424'}
              fill="none"
              stroke="#dedfeb"
              strokeDasharray="4 4"
            />
          ))}
          <path
            d="M8 121 C38 116 53 76 79 78 S128 104 150 98 S199 35 220 43 S274 88 291 76 S335 37 361 46 S403 30 432 13 V145 H8Z"
            fill="url(#wash)"
          />
          <use
            href="#trend"
            stroke="var(--accent)"
            strokeWidth="3.5"
            fill="none"
            strokeLinecap="round"
          />
          <circle cx="432" cy="13" r="11" fill="#e7e0ff" />
          <circle
            cx="432"
            cy="13"
            r="6"
            fill="var(--accent)"
            stroke="white"
            strokeWidth="2"
          />
        </svg>
        <div className={styles.days}>
          {['Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat', 'Sun'].map((day) => (
            <span key={day}>{day}</span>
          ))}
        </div>
      </div>
      <figcaption className={styles.receipt}>
        <span>
          <PackageCheck aria-hidden="true" size={23} />
        </span>
        <div>
          <strong>Order confirmed</strong>
          <small>3 units sold</small>
        </div>
        <Check size={17} aria-hidden="true" />
      </figcaption>
    </figure>
  );
}

function Actions() {
  return (
    <div className={styles.actions}>
      <PrimaryCTA to="/register">Get Started</PrimaryCTA>
      <SecondaryCTA to="/demo">
        <CirclePlay size={19} aria-hidden="true" />
        Live Demo
      </SecondaryCTA>
    </div>
  );
}

export function Home() {
  return (
    <PublicPageContainer title="Inventory and order management">
      <section className={styles.hero}>
        <div className={styles.wrap}>
          <div className={styles.copy}>
            <p className={styles.kicker}>
              <span />
              Multi-store retail management
            </p>
            <h1 tabIndex={-1}>
              Inventory and
              <br />
              orders, <em>in sync.</em>
            </h1>
            <p className={styles.lead}>
              Track stock, manage reservations and see confirmed sales across
              every store in one workspace.
            </p>
            <Actions />
          </div>
          <SalesPreview />
        </div>
      </section>
      <section className={styles.section}>
        <div className={styles.sectionTop}>
          <h2>From stockroom to sale</h2>
          <SecondaryCTA to="/features">
            All features <ArrowUpRight size={16} aria-hidden="true" />
          </SecondaryCTA>
        </div>
        <FeatureGrid compact />
      </section>
    </PublicPageContainer>
  );
}

export function Features() {
  return (
    <PublicPageContainer title="Features">
      <section className={styles.section}>
        <p className={styles.kicker}>Features</p>
        <h1 tabIndex={-1}>One workspace for your stores</h1>
        <p className={styles.lead}>
          Follow each product from the receiving dock to the sales report.
        </p>
        <h2 className="sr-only">RetailFlow capabilities</h2>
        <FeatureGrid />
        <Actions />
      </section>
    </PublicPageContainer>
  );
}

const layers = [
  [
    ShieldCheck,
    'Staff workspace',
    'React and TypeScript present the stores available to the signed-in user. The identity provider handles sign-in with authorization code and PKCE.',
  ],
  [
    Layers,
    'Application API',
    'ASP.NET Core validates each access token and checks current account permissions for the requested stores.',
  ],
  [
    Database,
    'PostgreSQL',
    'A single transaction records the order, prices, inventory changes and outgoing events. Confirmed sales reports read committed records.',
  ],
  [
    Workflow,
    'Worker and RabbitMQ',
    'The Worker expires holds and publishes saved events. Consumers record processed event IDs so a duplicate delivery can be recognized.',
  ],
] as const;

export function Architecture() {
  return (
    <PublicPageContainer title="Architecture">
      <section className={styles.section}>
        <p className={styles.kicker}>Architecture</p>
        <h1 tabIndex={-1}>How an order moves through RetailFlow</h1>
        <p className={styles.lead}>
          The API and background Worker share business rules and a PostgreSQL
          database. Stock decisions stay inside the database transaction.
        </p>
        <ol className={styles.flow}>
          {layers.map(([Icon, title, detail]) => (
            <li key={title}>
              <span className={styles.icon}>
                <Icon size={23} aria-hidden="true" />
              </span>
              <div>
                <h2>{title}</h2>
                <p>{detail}</p>
              </div>
            </li>
          ))}
        </ol>
        <SecondaryCTA to="/demo">
          Try a reservation <ArrowUpRight aria-hidden="true" size={17} />
        </SecondaryCTA>
      </section>
    </PublicPageContainer>
  );
}

const states = {
  ready: [12, 0, 'Reserve three units to see what changes.'],
  held: [
    12,
    3,
    'Three units are on hold. You can confirm or cancel the order.',
  ],
  confirmed: [9, 0, 'Order confirmed. Three units have left the store.'],
  cancelled: [12, 0, 'Order cancelled. All twelve units are available again.'],
} as const;

export function Demo() {
  const [step, setStep] = useState<keyof typeof states>('ready');
  const [onHand, reserved, message] = states[step];
  return (
    <PublicPageContainer title="Live Demo">
      <section className={styles.section}>
        <p className={styles.kicker}>Live Demo</p>
        <h1 tabIndex={-1}>Try a stock reservation</h1>
        <p className={styles.lead}>
          This interactive example uses fictional stock in your browser. It
          never reads or changes a real store.
        </p>
        <div className={styles.example}>
          <h2>Canvas tote</h2>
          <dl className={styles.metrics}>
            <div>
              <dt>On hand</dt>
              <dd>{onHand}</dd>
            </div>
            <div>
              <dt>Reserved</dt>
              <dd>{reserved}</dd>
            </div>
            <div>
              <dt>Available</dt>
              <dd>{onHand - reserved}</dd>
            </div>
          </dl>
          <p role="status">{message}</p>
          <div className={styles.actions}>
            <Button
              variant="primary"
              onClick={() =>
                setStep(
                  step === 'ready'
                    ? 'held'
                    : step === 'held'
                      ? 'confirmed'
                      : 'ready',
                )
              }
            >
              {step === 'ready'
                ? 'Reserve 3 units'
                : step === 'held'
                  ? 'Confirm order'
                  : 'Start over'}
            </Button>
            {step === 'held' && (
              <Button onClick={() => setStep('cancelled')}>Cancel order</Button>
            )}
          </div>
        </div>
      </section>
    </PublicPageContainer>
  );
}

export function Register() {
  return (
    <PublicPageContainer title="Get Started">
      <section className={styles.section}>
        <p className={styles.kicker}>Get Started</p>
        <h1 tabIndex={-1}>Get access to RetailFlow</h1>
        <p className={styles.lead}>
          Your organization manages accounts. Ask your RetailFlow administrator
          to add your work identity and assign your role at each store you need.
        </p>
        <p className={styles.lead}>
          Once your administrator confirms access, sign in with your
          organization’s identity provider.
        </p>
        <div className={styles.actions}>
          <PrimaryCTA to="/login">Sign In</PrimaryCTA>
          <SecondaryCTA to="/demo">Explore the demo</SecondaryCTA>
        </div>
      </section>
    </PublicPageContainer>
  );
}

export function NotFound() {
  return (
    <PublicPageContainer title="Page not found">
      <section className={styles.section}>
        <p className={styles.kicker}>404</p>
        <h1 tabIndex={-1}>Page not found</h1>
        <p className={styles.lead}>
          Check the address or return to the RetailFlow home page.
        </p>
        <div className={styles.actions}>
          <PrimaryCTA to="/">Return home</PrimaryCTA>
        </div>
      </section>
    </PublicPageContainer>
  );
}
