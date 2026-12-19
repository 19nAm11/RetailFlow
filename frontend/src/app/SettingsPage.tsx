import { signOut, useSession } from '@/shared/auth/session';
import { Button } from '@/shared/ui/controls';
import { PageHeading } from '@/shared/ui/PageHeading';
import styles from '@/shared/ui/page.module.css';

export function SettingsPage() {
  const session = useSession();
  if (session.kind !== 'authenticated') return null;
  const { account, name } = session;
  return (
    <>
      <PageHeading
        title="Settings"
        description="Your account and workspace access."
      />
      <section className={styles.panel} aria-labelledby="account-heading">
        <div className={styles.panelHeader}>
          <h2 id="account-heading">{name}</h2>
          <dl>
            <dt>Account access</dt>
            <dd>{account.isAdmin ? 'Administrator' : 'RetailFlow account'}</dd>
            <dt>Store memberships</dt>
            <dd>{account.memberships.length}</dd>
          </dl>
          <p>
            Your organization manages sign-in and store permissions. Contact
            your administrator to request changes.
          </p>
        </div>
        <div className={styles.panelHeader}>
          <Button onClick={() => void signOut()}>Sign out</Button>
        </div>
      </section>
    </>
  );
}
