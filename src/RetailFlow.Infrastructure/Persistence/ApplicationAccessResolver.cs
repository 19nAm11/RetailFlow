using Microsoft.EntityFrameworkCore;
using RetailFlow.Application.Access;
using RetailFlow.Infrastructure.Persistence.Entities;

namespace RetailFlow.Infrastructure.Persistence;

public sealed class ApplicationAccessResolver(RetailFlowDbContext db)
{
    /// <summary>Resolves local grants for an already validated external identity.</summary>
    public Task<ApplicationAccess?> ResolveAsync(string? issuer, string? subject, Guid? storeId = null,
        bool adminMfaSatisfied = false, CancellationToken cancellationToken = default) =>
        ResolveStoresAsync(issuer, subject, storeId is Guid id ? [id] : [], adminMfaSatisfied, cancellationToken);

    /// <summary>Resolves permissions shared by all requested stores.</summary>
    public async Task<ApplicationAccess?> ResolveStoresAsync(string? issuer, string? subject, Guid[] storeIds,
        bool adminMfaSatisfied, CancellationToken cancellationToken)
    {
        if (!UserAccount.IsValidIssuer(issuer) || !UserAccount.IsValidSubject(subject))
        {
            return null;
        }

        var grants = await db.UserAccounts.AsNoTracking()
            .Where(user => user.IdentityIssuer == issuer && user.IdentitySubject == subject && user.DisabledAt == null
                && !db.PendingAccess.Any(pending => pending.UserId == user.Id))
            .Select(user => new
            {
                user.Id,
                user.IsAdmin,
                Stores = db.Stores.Where(store => storeIds.Contains(store.Id)).Select(store => new
                {
                    store.IsActive,
                    Role = db.StoreMemberships.Where(membership => membership.UserId == user.Id
                        && membership.StoreId == store.Id && membership.RevokedAt == null)
                        .Select(membership => membership.Role).FirstOrDefault()
                }).ToList()
            }).SingleOrDefaultAsync(cancellationToken);

        if (grants is null)
        {
            return null;
        }

        var canAdminister = grants.IsAdmin && adminMfaSatisfied;
        var permissions = StorePermissions.None;

        if (grants.Stores.Count > 0 && grants.Stores.Count == storeIds.Length)
        {
            var adminPermissions = canAdminister ? ApplicationAccess.AdminStorePermissions : StorePermissions.None;
            permissions = grants.Stores.Select(store => adminPermissions |
                    (store.IsActive ? StoreRoles.GetPermissions(store.Role) : StorePermissions.None))
                .Aggregate((common, store) => common & store);
        }

        return new ApplicationAccess(grants.Id, canAdminister, permissions);
    }
}
