// @vitest-environment jsdom
import { act } from 'react';
import { createRoot } from 'react-dom/client';
import { MemoryRouter } from 'react-router';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { PublicLayout } from './PublicLayout';
import { Demo, Home, Register } from './PublicPages';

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
    expect(node.querySelector('main a[href="/login"]')).not.toBeNull();
    expect(node.querySelector('input,form')).toBeNull();
    expect(fetch).not.toHaveBeenCalled();
  });

  it('changes only sample stock on reserve, cancel and confirm', async () => {
    await act(() =>
      root.render(
        <MemoryRouter>
          <Demo />
        </MemoryRouter>,
      ),
    );
    const balances = () =>
      Array.from(node.querySelectorAll('dd'), (dd) => dd.textContent);
    async function click(label: string) {
      const button = Array.from(node.querySelectorAll('button')).find(
        (b) => b.textContent === label,
      );
      await act(() => button!.click());
    }
    expect(balances()).toEqual(['12', '0', '12']);
    await click('Reserve 3 units');
    expect(balances()).toEqual(['12', '3', '9']);
    await click('Cancel order');
    expect(balances()).toEqual(['12', '0', '12']);
    await click('Start over');
    await click('Reserve 3 units');
    await click('Confirm order');
    expect(balances()).toEqual(['9', '0', '9']);
    expect(node.querySelector('[role=status]')?.textContent).toContain(
      'confirmed',
    );
    expect(fetch).not.toHaveBeenCalled();
  });
});
