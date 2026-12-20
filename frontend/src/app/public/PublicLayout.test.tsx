// @vitest-environment jsdom
import { act } from 'react';
import { createRoot } from 'react-dom/client';
import { MemoryRouter } from 'react-router';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { PublicLayout } from './PublicLayout';
import { Home } from './Home';
import { Features } from './Features';
import { Architecture } from './Architecture';
import { pageMetadata } from './metadata';
import { Register } from './PublicPages';

describe('public layout', () => {
  let node: HTMLDivElement;
  let root: ReturnType<typeof createRoot>;
  beforeEach(() => {
    vi.stubGlobal('IS_REACT_ACT_ENVIRONMENT', true);
    vi.stubGlobal('matchMedia', () => ({
      matches: false,
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
    }));
    vi.stubGlobal('scrollTo', vi.fn());
    vi.stubGlobal('fetch', vi.fn());
    node = document.body.appendChild(document.createElement('div'));
    root = createRoot(node);
  });
  afterEach(async () => {
    await act(() => root.unmount());
    node.remove();
    vi.unstubAllGlobals();
  });

  it('links the public destinations with one main landmark and a skip link', async () => {
    await act(() =>
      root.render(
        <MemoryRouter>
          <PublicLayout>
            <Home />
          </PublicLayout>
        </MemoryRouter>,
      ),
    );
    const links = Array.from(node.querySelectorAll('header nav a'));
    expect(links.map((a) => a.getAttribute('href'))).toEqual([
      '/',
      '/features',
      '/architecture',
      '/demo',
      '/login',
      '/register',
    ]);
    expect(node.querySelector('[aria-current="page"]')?.textContent).toBe(
      'Home',
    );
    expect(node.querySelector('a')?.getAttribute('href')).toBe('#main-content');
    expect(node.querySelectorAll('main#main-content')).toHaveLength(1);
    expect(node.querySelector('footer nav')).not.toBeNull();
    expect(node.querySelector('main a[href="/register"]')).not.toBeNull();
    expect(node.querySelector('main a[href="/demo"]')).not.toBeNull();
    expect(fetch).not.toHaveBeenCalled();
  });

  it('explains the product and links to the engineering evidence', async () => {
    await act(() =>
      root.render(
        <MemoryRouter>
          <Home />
        </MemoryRouter>,
      ),
    );
    const headings = Array.from(
      node.querySelectorAll('h3'),
      (h) => h.textContent,
    );
    expect(headings).toEqual(
      expect.arrayContaining([
        'Multi-Store Management',
        'Product Catalog',
        'Inventory Tracking',
        'Order Processing',
        'Stock Reservations',
        'Sales Analytics',
        'Atomic Inventory Reservations',
        'Transactional Order Processing',
        'Reliable Event Processing',
        'Automated Testing',
      ]),
    );
    expect(node.querySelectorAll('ol li')).toHaveLength(3);
    expect(node.querySelector('main a[href="/architecture"]')).not.toBeNull();
    expect(node.querySelector('main a[href="/features"]')).not.toBeNull();
    expect(fetch).not.toHaveBeenCalled();
  });

  it('gives every feature an example and links to the anonymous demo', async () => {
    await act(() =>
      root.render(
        <MemoryRouter>
          <Features />
        </MemoryRouter>,
      ),
    );
    const previews = Array.from(node.querySelectorAll('section:has(figure)'));
    expect(
      previews.map((section) => section.querySelector('h2')?.textContent),
    ).toEqual([
      'Store management',
      'Product management',
      'Inventory management',
      'Stock movements',
      'Order reservations',
      'Order confirmation',
      'Cancellation',
      'Sales analytics',
      'Authentication',
      'Authorization',
      'Reliability',
    ]);
    for (const section of previews) {
      expect(section.querySelector('p')?.textContent).toBeTruthy();
      expect(section.querySelector('figure dd')?.textContent).toBeTruthy();
    }
    expect(node.querySelector('a[href="/demo"]')).not.toBeNull();
    expect(fetch).not.toHaveBeenCalled();
  });

  it('distinguishes the transaction from asynchronous delivery and links to the source', async () => {
    await act(() =>
      root.render(
        <MemoryRouter>
          <Architecture />
        </MemoryRouter>,
      ),
    );
    const diagrams = Array.from(node.querySelectorAll('figure'), (f) =>
      Array.from(f.querySelectorAll('strong'), (el) => el.textContent),
    );
    expect(diagrams).toEqual([
      ['React client', 'ASP.NET Core API', 'PostgreSQL'],
      ['PostgreSQL', 'Worker', 'RabbitMQ', 'Worker', 'PostgreSQL'],
    ]);
    expect(node.textContent).toContain('eventually consistent');
    expect(node.textContent).toContain('at-least-once');
    expect(
      node.querySelector('a[href="https://github.com/19nAm11/RetailFlow"]'),
    ).not.toBeNull();
    expect(fetch).not.toHaveBeenCalled();
  });

  it('only indexes public content and normalizes trailing slashes', () => {
    expect(pageMetadata('/features/')).toEqual(pageMetadata('/features'));
    for (const path of [
      '/app',
      '/app/settings',
      '/login',
      '/auth/callback',
      '/orders',
      '/unknown',
      '/sample',
      '/signed-out',
    ]) {
      expect(pageMetadata(path).robots).toContain('noindex');
      expect(pageMetadata(path).path).toBe('');
    }
  });

  it('explains provisioning without collecting credentials', async () => {
    await act(() =>
      root.render(
        <MemoryRouter initialEntries={['/register']}>
          <PublicLayout>
            <Register />
          </PublicLayout>
        </MemoryRouter>,
      ),
    );
    expect(node.querySelector('main')?.textContent).toContain('administrator');
    expect(node.querySelector('main')?.textContent).toContain(
      'Invitation only',
    );
    expect(node.querySelectorAll('main ol li')).toHaveLength(3);
    expect(node.querySelector('main ol')?.textContent).toContain(
      'Verify your email',
    );
    expect(node.querySelector('main a[href="/login"]')).not.toBeNull();
    expect(node.querySelector('input,form')).toBeNull();
    expect(fetch).not.toHaveBeenCalled();
  });
});
