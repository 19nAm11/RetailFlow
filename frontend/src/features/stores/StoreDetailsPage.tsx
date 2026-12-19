import { useQuery } from '@tanstack/react-query';
import { ArrowLeft, BarChart3, Boxes } from 'lucide-react';
import { Link, useLocation, useParams } from 'react-router';
import { isResourceId } from '@/shared/api/resourceId';
import { sessionApi, useSession } from '@/shared/auth/session';
import { Badge, Notice } from '@/shared/ui/feedback';
import { PageHeading } from '@/shared/ui/PageHeading';
import pageStyles from '@/shared/ui/page.module.css';
import { StoreEditor, StoreStatusAction } from './StoreActions';
import { StoreReadError } from './StoreReadError';
import { storeDetailKey } from './storeQueries';
import styles from './stores.module.css';

const utc = new Intl.DateTimeFormat('en-US', {
  dateStyle: 'medium',
  timeStyle: 'short',
  timeZone: 'UTC',
});

export function StoreDetailsPage() {
  const { storeId = '' } = useParams();
  const { search } = useLocation();
  const session = useSession();
  const validId = isResourceId(storeId);
  const detail = useQuery({
    queryKey: storeDetailKey(storeId),
    queryFn: ({ signal }) =>
      sessionApi.getStore(storeId, { signal }).then(({ data }) => data),
    enabled: validId && session.kind === 'authenticated',
  });
  const store = detail.data;
  const canManage = session.kind === 'authenticated' && session.account.isAdmin;

  return (
    <>
      <Link className={styles.backLink} to={`/app/stores${search}`}>
        <ArrowLeft size={16} aria-hidden="true" /> Back to stores
      </Link>
      <PageHeading
        title={!detail.isError && store ? store.name : 'Store details'}
        description={
          !detail.isError && store
            ? `${store.code} · ${[store.city, store.region, store.countryCode].filter(Boolean).join(', ')}`
            : 'View status and location information.'
        }
      >
        {canManage && store && !detail.isError && (
          <div className={styles.detailsActions}>
            <StoreEditor store={store} />
            <StoreStatusAction store={store} />
          </div>
        )}
      </PageHeading>
      {!validId || session.kind !== 'authenticated' ? (
        <Notice tone="neutral">This store could not be found.</Notice>
      ) : detail.isPending ? (
        <p role="status" className={styles.state}>
          Loading store details…
        </p>
      ) : detail.isError ? (
        <StoreReadError error={detail.error} retry={detail.refetch} />
      ) : (
        store && (
          <section
            className={pageStyles.panel}
            aria-labelledby="store-information"
          >
            <div className={pageStyles.panelHeader}>
              <h2 id="store-information">Store information</h2>
            </div>
            <dl className={styles.definitionList}>
              <div>
                <dt>Status</dt>
                <dd>
                  <Badge tone={store.isActive ? 'success' : 'neutral'}>
                    {store.isActive ? 'Active' : 'Inactive'}
                  </Badge>
                </dd>
              </div>
              <div>
                <dt>Store code</dt>
                <dd>{store.code}</dd>
              </div>
              <div>
                <dt>City</dt>
                <dd>{store.city}</dd>
              </div>
              <div>
                <dt>Region</dt>
                <dd>{store.region || '—'}</dd>
              </div>
              <div>
                <dt>Country code</dt>
                <dd>{store.countryCode}</dd>
              </div>
              <div>
                <dt>Created (UTC)</dt>
                <dd>
                  <time dateTime={store.createdAt}>
                    {utc.format(new Date(store.createdAt))}
                  </time>
                </dd>
              </div>
              <div>
                <dt>Updated (UTC)</dt>
                <dd>
                  <time dateTime={store.updatedAt}>
                    {utc.format(new Date(store.updatedAt))}
                  </time>
                </dd>
              </div>
            </dl>
            <div className={`${styles.detailFooter} ${styles.detailsActions}`}>
              <Link
                className={styles.detailsLink}
                to={`/app?store=${store.id}`}
              >
                <BarChart3 size={17} aria-hidden="true" /> View store overview
              </Link>
              <Link
                className={styles.detailsLink}
                to={`/app/inventory?store=${store.id}`}
              >
                <Boxes size={17} aria-hidden="true" /> View store inventory
              </Link>
            </div>
          </section>
        )
      )}
    </>
  );
}
