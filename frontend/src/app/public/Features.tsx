import {
  ArrowLeftRight,
  BarChart3,
  Boxes,
  CircleCheck,
  CircleX,
  ClipboardList,
  KeyRound,
  Package,
  RefreshCw,
  ShieldCheck,
  Store,
} from 'lucide-react';
import { PrimaryCTA, PublicPageContainer, SecondaryCTA } from './PublicLayout';
import site from './public.module.css';
import styles from './details.module.css';

const features = [
  [
    Store,
    'Store management',
    'Similar store names can lead to changes at the wrong location. Search by name, code or city and check the store details before opening its inventory. Administrators can edit or disable locations.',
    'Store details',
    [
      ['Store', 'Downtown'],
      ['Code', 'DT01'],
      ['Status', 'Active'],
    ],
  ],
  [
    Package,
    'Product management',
    'Price changes can make older orders hard to reconcile. Administrators maintain SKUs, prices and active status in a shared catalog. Each order keeps its original unit prices, so the receipt still adds up after a price change.',
    'Product catalog',
    [
      ['SKU', 'BAG-12'],
      ['Name', 'Canvas tote'],
      ['Price', '$24.00'],
    ],
  ],
  [
    Boxes,
    'Inventory management',
    'A shelf count includes items promised to other shoppers. Check the available balance against the reorder threshold before promising more. Store managers can receive stock or record a correction with a reason.',
    'Canvas tote',
    [
      ['On hand', '12'],
      ['Reserved', '3'],
      ['Available', '9'],
    ],
  ],
  [
    ArrowLeftRight,
    'Stock movements',
    'When a count changes between shifts, filter movement history by product, date and movement type. The recorded change and reason help the next shift distinguish a delivery from a manual correction.',
    'Movement history',
    [
      ['Type', 'Receipt'],
      ['Quantity', '+12'],
      ['Reason', 'Morning delivery'],
    ],
  ],
  [
    ClipboardList,
    'Order reservations',
    'Two carts may compete for the same units. Submit the full cart to reserve every line together. If any line is short, the team can revise the order without leaving a partial hold behind.',
    'Order #1047',
    [
      ['Status', 'Reserved'],
      ['Canvas tote', '3 × $24.00'],
      ['Total', '$72.00'],
    ],
  ],
  [
    CircleCheck,
    'Order confirmation',
    'A hold alone does not mean a sale is complete. Confirm the reserved order before it expires to reduce on-hand stock, clear the hold and include the sale in reporting.',
    'After confirmation',
    [
      ['Status', 'Confirmed'],
      ['On hand', '9'],
      ['Sale', '$72.00'],
    ],
  ],
  [
    CircleX,
    'Cancellation',
    'An abandoned cart can block another sale. Cancel a reserved order to release its units immediately. The expiry worker also releases overdue holds, keeping stock available for other shoppers.',
    'If cancelled instead',
    [
      ['Status', 'Cancelled'],
      ['Reserved', '0'],
      ['Available', '12'],
    ],
  ],
  [
    BarChart3,
    'Sales analytics',
    'Order counts alone can overstate revenue. Filter sales by store and date, review daily order statuses and rank products by confirmed units sold. Compare what customers ordered with what actually sold.',
    'Confirmed sales',
    [
      ['Store', 'Downtown'],
      ['Orders', '1'],
      ['Sales', '$72.00'],
    ],
  ],
  [
    KeyRound,
    'Authentication',
    'Staff should not need another password for a store tool. RetailFlow redirects sign-in to the configured identity provider and checks the account before opening the workspace. An expired session prompts a fresh sign-in.',
    'Sign in to RetailFlow',
    [
      ['Sign-in method', 'Work identity'],
      ['Action', 'Continue to sign in'],
    ],
  ],
  [
    ShieldCheck,
    'Authorization',
    'A person who reviews stock may have no authority to change it. The API checks current store assignments and roles. Viewers can inspect stock, while inventory corrections require a manager assignment.',
    'Store access',
    [
      ['Store', 'Lakeside'],
      ['Role', 'Viewer'],
      ['Inventory', 'Read only'],
    ],
  ],
  [
    RefreshCw,
    'Reliability',
    'A lost response can leave staff unsure whether an order was saved. Retry the same saved submission in the same tab. The API recognizes the original request so the team can recover the order without reserving the cart twice.',
    'Create order',
    [
      ['Submission', 'Saved in this tab'],
      ['Action', 'Retry same submission'],
    ],
  ],
] as const;

export function Features() {
  return (
    <PublicPageContainer>
      <div className={styles.intro}>
        <section className={site.section}>
          <p className={site.kicker}>Features</p>
          <h1 tabIndex={-1}>One workspace for your stores</h1>
          <p className={site.lead}>
            Follow a canvas tote from delivery to checkout. The interface
            examples below use fictional records.
          </p>
          <div className={site.actions}>
            <PrimaryCTA to="/demo">Explore Live Demo</PrimaryCTA>
          </div>
        </section>
      </div>
      <div className={styles.catalog}>
        {features.map(([Icon, title, copy, screen, rows]) => (
          <section key={title} className={styles.feature}>
            <div>
              <span className={site.icon}>
                <Icon aria-hidden="true" />
              </span>
              <h2>{title}</h2>
              <p>{copy}</p>
            </div>
            <figure>
              <figcaption>
                {screen}
                <span>Preview</span>
              </figcaption>
              <dl>
                {rows.map(([key, value]) => (
                  <div key={key}>
                    <dt>{key}</dt>
                    <dd>{value}</dd>
                  </div>
                ))}
              </dl>
            </figure>
          </section>
        ))}
      </div>
      <section className={site.closing}>
        <h2>Explore the store dashboard</h2>
        <div className={site.actions}>
          <PrimaryCTA to="/demo">Explore Live Demo</PrimaryCTA>
          <SecondaryCTA to="/architecture">View architecture</SecondaryCTA>
        </div>
      </section>
    </PublicPageContainer>
  );
}
