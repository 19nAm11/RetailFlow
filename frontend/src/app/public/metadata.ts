const pages = new Map<string, readonly [string, string]>([
  [
    '/',
    [
      'Inventory management for modern retail',
      'Manage inventory across multiple stores, process orders reliably, and track business operations in one place.',
    ],
  ],
  [
    '/features',
    [
      'Features',
      'Explore store management, product pricing, inventory movements, order reservations, sales analytics and team access in RetailFlow.',
    ],
  ],
  [
    '/architecture',
    [
      'Architecture',
      'Follow a RetailFlow order through ASP.NET Core, PostgreSQL transactions, the outbox, RabbitMQ and background workers.',
    ],
  ],
  [
    '/demo',
    [
      'Live Demo',
      'Explore a read-only dashboard of fictional stores, inventory, orders and confirmed sales. No account required.',
    ],
  ],
  [
    '/demo/stores',
    [
      'Demo stores',
      'Browse five fictional stores and inspect their stock and sales summaries.',
    ],
  ],
  [
    '/demo/products',
    [
      'Demo products',
      'Search the fictional catalog by SKU or name and compare current prices.',
    ],
  ],
  [
    '/demo/inventory',
    [
      'Demo inventory',
      'Compare available, on-hand and reserved units by store in the read-only demo.',
    ],
  ],
  [
    '/demo/orders',
    [
      'Demo orders',
      'Explore fictional order histories, statuses and historical unit prices.',
    ],
  ],
  [
    '/demo/analytics',
    [
      'Demo analytics',
      'Review confirmed sales, daily trends, top products and low stock in the demo.',
    ],
  ],
  [
    '/register',
    [
      'Get Started',
      'Learn how to accept a RetailFlow invitation, verify your work email and get approved for your stores.',
    ],
  ],
] as const);

export const indexedPaths = Array.from(pages.keys());

export function pageMetadata(pathname: string, missing = false) {
  const path = pathname.replace(/\/+$/, '') || '/';
  const page = pages.get(path);
  const title = missing ? 'Page not found' : (page?.[0] ?? 'Staff sign-in');
  const description = missing
    ? 'Find your way back to RetailFlow.'
    : (page?.[1] ??
      'Sign in through your organization to access the RetailFlow workspace.');
  return {
    title: title + ' | RetailFlow',
    description,
    robots: page && !missing ? 'index, follow' : 'noindex, nofollow',
    path: page && !missing ? path : '',
  };
}

export function syncMetadata(pathname: string, missing: boolean) {
  const meta = pageMetadata(pathname, missing);
  // Auth cards and the workspace set their own document titles.
  if (meta.path || missing) document.title = meta.title;
  for (const [selector, value] of [
    ['name="description"', meta.description],
    ['name="robots"', meta.robots],
    ['property="og:title"', meta.title],
    ['property="og:description"', meta.description],
  ] as const) {
    document.head
      .querySelector<HTMLMetaElement>('meta[' + selector + ']')
      ?.setAttribute('content', value);
  }
  const origin = document.head.querySelector<HTMLMetaElement>(
    'meta[name="site-origin"]',
  )?.content;
  if (origin) {
    document.head.querySelector('meta[property="og:url"]')?.remove();
    if (meta.path) {
      const tag = document.createElement('meta');
      tag.setAttribute('property', 'og:url');
      tag.content = origin + meta.path;
      document.head.append(tag);
    }
  }
}
