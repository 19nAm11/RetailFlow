import {
  ArrowRight,
  ArrowUpRight,
  ArrowLeftRight,
  BarChart3,
  Boxes,
  CirclePlay,
  ClipboardList,
  Database,
  FlaskConical,
  Layers,
  LockKeyhole,
  Package,
  Store,
  Timer,
  Workflow,
} from 'lucide-react';
import { PrimaryCTA, PublicPageContainer, SecondaryCTA } from './PublicLayout';
import { ProductPreview } from './ProductPreview';
import styles from './public.module.css';

const features = [
  [
    Store,
    'Multi-Store Management',
    'Switch locations to see the stock, orders and sales for each store you manage.',
  ],
  [
    Package,
    'Product Catalog',
    'Find a product by name or SKU. Keep current prices and active listings in one shared catalog.',
  ],
  [
    Boxes,
    'Inventory Tracking',
    'See on-hand and available quantities side by side. Trace receipts and corrections in movement history.',
  ],
  [
    ClipboardList,
    'Order Processing',
    'Build a cart across products and review each item at the price captured when the order was placed.',
  ],
  [
    Timer,
    'Stock Reservations',
    'Hold units for checkout and release them on cancellation or expiry.',
  ],
  [
    BarChart3,
    'Sales Analytics',
    'Compare daily activity and rank products by units sold, using confirmed sales for revenue.',
  ],
] as const;

const steps = [
  [
    'Receive stock',
    'A manager receives 12 canvas totes and records the reason for the change.',
    '12 available',
  ],
  [
    'Reserve a cart',
    'An associate sets aside three totes. All 12 are still on hand, but only nine can go into another cart.',
    '3 reserved',
  ],
  [
    'Confirm the sale',
    'At checkout, three totes leave stock and their original order prices count toward sales.',
    '9 on hand',
  ],
] as const;

const engineering = [
  [
    LockKeyhole,
    'Atomic Inventory Reservations',
    'PostgreSQL checks availability as it updates each balance. A shortage rolls back the whole cart.',
  ],
  [
    Database,
    'Transactional Order Processing',
    'Order lines, stock movements and outgoing events commit together.',
  ],
  [
    Workflow,
    'Reliable Event Processing',
    'A Worker retries publication. Consumers record event IDs to recognize redeliveries.',
  ],
  [
    FlaskConical,
    'Automated Testing',
    'Tests cover competing reservations, broker outages and browser sign-in flows.',
  ],
] as const;

function Actions() {
  return (
    <div className={styles.actions}>
      <PrimaryCTA to="/demo" arrow={false}>
        <CirclePlay size={19} aria-hidden="true" />
        Explore Live Demo
      </PrimaryCTA>
      <SecondaryCTA to="/register">
        Get Started <ArrowRight size={17} aria-hidden="true" />
      </SecondaryCTA>
    </div>
  );
}

export function Home() {
  return (
    <PublicPageContainer>
      <div className={styles.showcase}>
        <svg
          className={styles.waves}
          viewBox="0 0 1440 600"
          preserveAspectRatio="none"
          aria-hidden="true"
        >
          {Array.from({ length: 28 }, (_, i) => (
            <path
              key={i}
              d={`M-20 ${70 + i * 10} C220 ${90 + i * 5} 220 ${430 + i * 6} 730 430 S1170 ${70 + i * 12} 1460 ${20 + i * 12}`}
            />
          ))}
        </svg>
        <section className={styles.hero}>
          <p className={styles.eyebrow}>
            <Layers size={16} aria-hidden="true" />
            Multi-store retail platform
          </p>
          <h1 tabIndex={-1}>
            Inventory Management <br />
            Built for <em>Modern Retail</em>
          </h1>
          <p className={styles.lead}>
            Manage inventory across multiple stores, process orders reliably,
            and track business operations in one place.
          </p>
          <Actions />
        </section>
        <ProductPreview />
      </div>
      <section className={styles.section}>
        <p className={styles.kicker}>Product overview</p>
        <div className={styles.sectionTop}>
          <h2>One workspace, from stockroom to sale</h2>
          <SecondaryCTA to="/features">
            All features <ArrowUpRight size={16} aria-hidden="true" />
          </SecondaryCTA>
        </div>
        <p className={styles.lead}>
          Store teams work from the same inventory records. When an associate
          reserves a product, a manager can see why fewer units are available
          and which order holds them.
        </p>
        <section aria-label="Features" className={styles.grid}>
          {features.map(([Icon, title, description]) => (
            <article key={title}>
              <span className={styles.icon}>
                <Icon aria-hidden="true" />
              </span>
              <h3>{title}</h3>
              <p>{description}</p>
            </article>
          ))}
        </section>
      </section>
      <div className={styles.tint}>
        <section className={styles.section}>
          <p className={styles.kicker}>How it works</p>
          <h2>Follow a tote through checkout</h2>
          <ol className={styles.steps}>
            {steps.map(([title, text, result], i) => (
              <li key={title}>
                <span>0{i + 1}</span>
                <h3>{title}</h3>
                <p>{text}</p>
                <strong>
                  <ArrowLeftRight size={16} aria-hidden="true" />
                  {result}
                </strong>
              </li>
            ))}
          </ol>
          <PrimaryCTA to="/demo/orders">Explore demo orders</PrimaryCTA>
        </section>
      </div>
      <div className={styles.dark}>
        <section className={styles.section}>
          <div>
            <p className={styles.kicker}>Engineering highlights</p>
            <h2>What keeps stock accurate?</h2>
            <p className={styles.lead}>
              Two people can reach for the last item at the same time. The
              database decides which cart can reserve it.
            </p>
            <div className={styles.actions}>
              <SecondaryCTA to="/architecture">
                Explore architecture{' '}
                <ArrowUpRight size={17} aria-hidden="true" />
              </SecondaryCTA>
            </div>
          </div>
          <div className={styles.engineering}>
            {engineering.map(([Icon, title, detail]) => (
              <article key={title}>
                <Icon aria-hidden="true" />
                <h3>{title}</h3>
                <p>{detail}</p>
              </article>
            ))}
          </div>
        </section>
      </div>
      <section className={styles.closing}>
        <h2>See RetailFlow in action</h2>
        <p>
          Explore fictional stores, stock levels and order history. No account
          required.
        </p>
        <Actions />
      </section>
    </PublicPageContainer>
  );
}
