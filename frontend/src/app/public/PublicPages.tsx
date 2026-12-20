import { PrimaryCTA, PublicPageContainer, SecondaryCTA } from './PublicLayout';
import styles from './public.module.css';

export function Register() {
  return (
    <PublicPageContainer>
      <section className={`${styles.section} ${styles.enrollment}`}>
        <div>
          <p className={styles.kicker}>Invitation only</p>
          <h1 tabIndex={-1}>Get access to RetailFlow</h1>
          <p className={styles.lead}>
            Ask your administrator to invite your work email. Already set up?
            Sign in with your organization’s identity provider.
          </p>
          <div className={styles.actions}>
            <PrimaryCTA to="/login">Continue to sign in</PrimaryCTA>
            <SecondaryCTA to="/demo">Explore the demo</SecondaryCTA>
          </div>
        </div>
        <aside className={styles.invitation} aria-labelledby="invite-steps">
          <h2 id="invite-steps">Using your invitation</h2>
          <ol>
            <li>
              <strong>Verify your email</strong>Open the invitation from your
              identity provider. Ask your administrator for a new link if it
              expires.
            </li>
            <li>
              <strong>Complete your profile</strong>Confirm your name and set
              your password on the provider’s secure page.
            </li>
            <li>
              <strong>Sign in for store approval</strong>Return here to sign in.
              Your administrator assigns a role for each approved store.
            </li>
          </ol>
        </aside>
      </section>
    </PublicPageContainer>
  );
}

export function NotFound() {
  return (
    <PublicPageContainer>
      <section className={styles.section}>
        <p className={styles.kicker}>404</p>
        <h1 tabIndex={-1}>Page not found</h1>
        <p className={styles.lead}>
          Check the address or return to the RetailFlow home page.
        </p>
        <div className={styles.actions}>
          <PrimaryCTA to="/">Return home</PrimaryCTA>
          <SecondaryCTA to="/demo">Explore Live Demo</SecondaryCTA>
        </div>
      </section>
    </PublicPageContainer>
  );
}
