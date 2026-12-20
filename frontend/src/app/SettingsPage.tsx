import { useAccessibleStores } from '@/features/stores/useAccessibleStores';
import { providerAccountUrl, signOut, useSession } from '@/shared/auth/session';
import { Button } from '@/shared/ui/controls';
import { PageHeading } from '@/shared/ui/PageHeading';
import styles from '@/shared/ui/page.module.css';
import accountStyles from './settings.module.css';

export function SettingsPage() {
  const session = useSession();
  const { directory } = useAccessibleStores(
    session.kind === 'authenticated' && session.account.memberships.length > 0,
  );
  if (session.kind !== 'authenticated') return null;
  const { account, name } = session;
  const url = providerAccountUrl();
  const stores = new Map(
    directory.data?.map((store) => [store.id, store.name]),
  );
  return (
    <>
      <PageHeading
        title="Settings"
        description="Your account and workspace access."
      />
      <div className={accountStyles.grid}>
        <section className={styles.panel} aria-labelledby="account-heading">
          <div className={styles.panelHeader}>
            <h2 id="account-heading">{name}</h2>
            <dl>
              <div>
                <dt>Workspace</dt>
                <dd>Onboarding complete</dd>
              </div>
              <div>
                <dt>Email verification</dt>
                <dd>
                  {account.emailVerified === null
                    ? 'Status unavailable'
                    : account.emailVerified
                      ? 'Verified'
                      : 'Unverified'}
                </dd>
              </div>
              <div>
                <dt>Account access</dt>
                <dd>
                  {account.isAdmin ? 'Administrator' : 'RetailFlow account'}
                </dd>
              </div>
            </dl>
            {url && (
              <a
                className={styles.link}
                href={url}
                target="_blank"
                rel="noopener noreferrer"
              >
                Manage profile and password (new tab)
              </a>
            )}
            <p>Sign out and back in to refresh provider details.</p>
            <Button onClick={() => void signOut()}>Sign out</Button>
          </div>
        </section>
        <section className={styles.panel} aria-labelledby="grants-heading">
          <div className={styles.panelHeader}>
            <h2 id="grants-heading">
              Store memberships ({account.memberships.length})
            </h2>
            {account.isAdmin && (
              <p>
                Administrator permissions apply across stores. Store-specific
                roles are listed separately.
              </p>
            )}
            <dl>
              {account.memberships.map((grant) => (
                <div key={grant.storeId}>
                  <dt>{stores.get(grant.storeId) ?? grant.storeId}</dt>
                  <dd>{grant.role}</dd>
                </div>
              ))}
            </dl>
            <p>
              Contact your administrator to request changes to your store
              permissions.
            </p>
          </div>
        </section>
      </div>
    </>
  );
}
