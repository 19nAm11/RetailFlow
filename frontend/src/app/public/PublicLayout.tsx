import { ArrowRight, Menu, Warehouse } from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { Link, NavLink, Outlet, useLocation } from 'react-router';
import { Dialog } from '@/shared/ui/Dialog';
import { Button } from '@/shared/ui/controls';
import styles from './public.module.css';

const links = [
  ['/', 'Home'],
  ['/features', 'Features'],
  ['/architecture', 'Architecture'],
  ['/demo', 'Live Demo'],
] as const;

type ActionProps = { to: string; children: ReactNode; arrow?: boolean };

export function PrimaryCTA({ to, children, arrow = true }: ActionProps) {
  return (
    <Link className={styles.primary} to={to}>
      {children}
      {arrow && <ArrowRight size={17} aria-hidden="true" />}
    </Link>
  );
}

export function SecondaryCTA({ to, children }: ActionProps) {
  return (
    <Link className={styles.secondary} to={to}>
      {children}
    </Link>
  );
}

export function Wordmark() {
  return (
    <>
      <span>
        <Warehouse size={22} aria-hidden="true" />
      </span>
      RetailFlow
    </>
  );
}

function Brand() {
  return (
    <Link to="/" className={styles.brand} aria-label="RetailFlow home">
      <Wordmark />
    </Link>
  );
}

export function PublicNavigation({ mobile = false }: { mobile?: boolean }) {
  return (
    <nav
      aria-label="Main"
      className={mobile ? styles.drawer : styles.navigation}
    >
      {links.map(([path, label]) => (
        <NavLink key={path} to={path} end={path !== '/demo'}>
          {label}
        </NavLink>
      ))}
      <NavLink to="/login" className={styles.login}>
        Sign In
      </NavLink>
      <PrimaryCTA to="/register">Get Started</PrimaryCTA>
    </nav>
  );
}

export function MobileNavigation() {
  const [open, setOpen] = useState(false);
  const navigated = useRef(false);
  const { pathname } = useLocation();
  useEffect(() => {
    const desktop = window.matchMedia('(min-width: 56rem)');
    function resize() {
      if (desktop.matches) setOpen(false);
    }
    desktop.addEventListener('change', resize);
    return () => desktop.removeEventListener('change', resize);
  }, []);
  return (
    <div className={styles.mobile}>
      <Dialog
        drawer
        title="RetailFlow navigation"
        open={open}
        onOpenChange={setOpen}
        trigger={
          <Button variant="ghost" size="icon" aria-label="Open navigation">
            <Menu aria-hidden="true" />
          </Button>
        }
        onCloseAutoFocus={(event) => {
          if (navigated.current) {
            event.preventDefault();
            // Radix releases its focus trap after the new route may already have mounted.
            document
              .querySelector<HTMLElement>('main h1')
              ?.focus({ preventScroll: true });
          } else if (window.matchMedia('(min-width: 56rem)').matches) {
            event.preventDefault();
            const nav = document.querySelector('header nav');
            (
              nav?.querySelector<HTMLAnchorElement>('a[aria-current]') ??
              nav?.querySelector<HTMLAnchorElement>('a')
            )?.focus();
          }
          navigated.current = false;
        }}
      >
        <div
          onClick={(event) => {
            const link =
              event.target instanceof Element && event.target.closest('a');
            if (
              !link ||
              event.ctrlKey ||
              event.metaKey ||
              event.shiftKey ||
              event.altKey
            )
              return;
            navigated.current = link.pathname !== pathname;
            setOpen(false);
          }}
        >
          <PublicNavigation mobile />
        </div>
      </Dialog>
    </div>
  );
}

export function PublicHeader() {
  return (
    <header className={styles.header}>
      <div className={styles.bar}>
        <Brand />
        <PublicNavigation />
        <MobileNavigation />
      </div>
    </header>
  );
}

export function PublicFooter() {
  return (
    <footer className={styles.footer}>
      <div className={styles.bar}>
        <Brand />
        <nav aria-label="Footer">
          {links.slice(1).map(([path, label]) => (
            <Link key={path} to={path}>
              {label}
            </Link>
          ))}
          <a href="https://github.com/19nAm11/RetailFlow">GitHub</a>
        </nav>
      </div>
    </footer>
  );
}

export function PublicPageContainer({ children }: { children: ReactNode }) {
  return (
    <main id="main-content" tabIndex={-1} className={styles.content}>
      {children}
    </main>
  );
}

export function PublicLayout({ children }: { children?: ReactNode }) {
  const { pathname } = useLocation();
  const previous = useRef(pathname);
  useEffect(() => {
    // Leave the skip link first on a fresh document and on same-page anchors.
    if (previous.current === pathname) return;
    previous.current = pathname;
    const frame = requestAnimationFrame(() => {
      document
        .querySelector<HTMLElement>('main h1')
        ?.focus({ preventScroll: true });
      window.scrollTo(0, 0);
    });
    return () => cancelAnimationFrame(frame);
  }, [pathname]);
  return (
    <div className={styles.site}>
      <a className="skip-link" href="#main-content">
        Skip to main content
      </a>
      <PublicHeader />
      {children ?? <Outlet />}
      <PublicFooter />
    </div>
  );
}
