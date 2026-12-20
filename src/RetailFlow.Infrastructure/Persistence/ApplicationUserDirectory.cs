using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Application.Access;
using RetailFlow.Infrastructure.Persistence.Entities;

namespace RetailFlow.Infrastructure.Persistence;

public sealed record StoreGrant(Guid UserId, Guid StoreId, string Role, DateTime GrantedAt);

public sealed record StoreMembershipAccess(Guid UserId, Guid StoreId, string Role, DateTime GrantedAt, StorePermissions[] Permissions);

public sealed record AccountProfile(Guid Id, DateTime CreatedAt, bool IsAdmin, StorePermissions[] GlobalStorePermissions,
    StoreMembershipAccess[] Memberships)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? EmailVerified { get; init; }
}

public sealed record AdminUserDetails(Guid Id, bool IsAdmin, DateTime CreatedAt, DateTime? DisabledAt, string IdentityIssuer,
    string IdentitySubject, IReadOnlyList<StoreGrant> Memberships);

public sealed record AdminUserSummary(Guid Id, bool IsAdmin, DateTime CreatedAt, DateTime? DisabledAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool PendingApproval = false);

public sealed record AdminUserPosition(DateTime CreatedAt, Guid Id);

public sealed record InitialStoreMembership(Guid StoreId, string Role);

public enum UserProvisioningStatus { Created, DuplicateIdentity, StoreNotFound }

public sealed record UserProvisioningResult(UserProvisioningStatus Status, AdminUserDetails? User = null);

public enum MembershipChangeStatus { Created, Existing, Revoked, Missing }

public sealed record MembershipChange(MembershipChangeStatus Status, StoreGrant? Grant = null);

public sealed class ApplicationUserDirectory(RetailFlowDbContext db, DbContextOptions<RetailFlowDbContext> options)
{
    public Task<bool> IsDisabledAsync(string issuer, string subject, CancellationToken ct) =>
        db.UserAccounts.AnyAsync(user => user.IdentityIssuer == issuer && user.IdentitySubject == subject &&
            user.DisabledAt != null, ct);

    public async Task<bool> AcceptInvitationAsync(string issuer, string subject, CancellationToken ct)
    {
        // Only the validated issuer and subject identify this user. Never merge by email.
        var existing = db.UserAccounts.AsNoTracking()
            .Where(u => u.IdentityIssuer == issuer && u.IdentitySubject == subject)
            .Select(u => (bool?)(u.DisabledAt == null && db.PendingAccess.Any(p => p.UserId == u.Id)));
        if (await existing.SingleOrDefaultAsync(ct) is bool pending)
        {
            return pending;
        }

        var user = new UserAccount
        {
            Id = Guid.NewGuid(),
            IdentityIssuer = issuer,
            IdentitySubject = subject,
            CreatedAt = DateTime.UtcNow
        };
        db.UserAccounts.Add(user);
        db.PendingAccess.Add(new PendingAccess { UserId = user.Id });
        db.AccessAudit.Add(Audit(user.Id, user.Id, "user.accept-invite", user.CreatedAt));
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
        { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "uq_users_identity" })
        {
            // A parallel request won. Re-read the committed state without granting access.
            db.ChangeTracker.Clear();
            return await existing.SingleOrDefaultAsync(ct) == true;
        }
    }

    public async Task<AccountProfile?> GetProfileAsync(Guid userId, bool adminMfaSatisfied,
        CancellationToken cancellationToken)
    {
        var account = await db.UserAccounts.AsNoTracking()
            .Where(user => user.Id == userId && user.DisabledAt == null && !db.PendingAccess.Any(pending => pending.UserId == user.Id))
            .Select(user => new
            {
                user.Id,
                user.CreatedAt,
                user.IsAdmin,
                Memberships = db.StoreMemberships
                    .Where(grant => grant.UserId == user.Id && grant.RevokedAt == null && grant.Store.IsActive)
                    .OrderBy(grant => grant.StoreId)
                    .Select(grant => new StoreGrant(grant.UserId, grant.StoreId, grant.Role, grant.GrantedAt)).ToList()
            }).SingleOrDefaultAsync(cancellationToken);

        if (account is null)
        {
            return null;
        }

        var canAdminister = account.IsAdmin && adminMfaSatisfied;
        var globalPermissions = canAdminister ? ApplicationAccess.AdminStorePermissions : StorePermissions.None;
        return new AccountProfile(account.Id, account.CreatedAt, canAdminister, ToPermissionList(globalPermissions),
            account.Memberships.Select(grant => new StoreMembershipAccess(grant.UserId, grant.StoreId, grant.Role, grant.GrantedAt,
                ToPermissionList(StoreRoles.GetPermissions(grant.Role) | globalPermissions))).ToArray());
    }

    public Task<AdminUserDetails?> GetUserAsync(Guid userId, CancellationToken cancellationToken) =>
        db.UserAccounts.AsNoTracking().Where(user => user.Id == userId)
            .Select(user => new AdminUserDetails(user.Id, user.IsAdmin, user.CreatedAt, user.DisabledAt, user.IdentityIssuer,
                user.IdentitySubject, db.StoreMemberships.Where(grant => grant.UserId == user.Id && grant.RevokedAt == null)
                    .OrderBy(grant => grant.StoreId)
                    .Select(grant => new StoreGrant(grant.UserId, grant.StoreId, grant.Role, grant.GrantedAt)).ToList()))
            .SingleOrDefaultAsync(cancellationToken);

    public Task<List<AdminUserSummary>> ListUsersAsync(bool? enabled, bool descending, AdminUserPosition? after, int limit,
        CancellationToken cancellationToken)
    {
        var users = db.UserAccounts.AsNoTracking();
        if (enabled is bool filter)
        {
            users = users.Where(user => (user.DisabledAt == null) == filter);
        }

        if (after is not null)
        {
            var createdAt = after.CreatedAt;
            var id = after.Id;
            users = descending
                ? users.Where(user => EF.Functions.LessThan(ValueTuple.Create(user.CreatedAt, user.Id), ValueTuple.Create(createdAt, id)))
                : users.Where(user => EF.Functions.GreaterThan(ValueTuple.Create(user.CreatedAt, user.Id), ValueTuple.Create(createdAt, id)));
        }

        var ordered = descending ? users.OrderByDescending(user => user.CreatedAt).ThenByDescending(user => user.Id)
            : users.OrderBy(user => user.CreatedAt).ThenBy(user => user.Id);
        return ordered.Take(limit + 1).Select(user => new AdminUserSummary(user.Id, user.IsAdmin, user.CreatedAt, user.DisabledAt,
            db.PendingAccess.Any(pending => pending.UserId == user.Id)))
            .ToListAsync(cancellationToken);
    }

    public Task<StoreGrant?> GetMembershipAsync(Guid userId, Guid storeId, CancellationToken cancellationToken) =>
        db.StoreMemberships.AsNoTracking().Where(grant => grant.UserId == userId && grant.StoreId == storeId && grant.RevokedAt == null)
            .Select(grant => new StoreGrant(grant.UserId, grant.StoreId, grant.Role, grant.GrantedAt)).SingleOrDefaultAsync(cancellationToken);

    public Task<MembershipChange> ChangeMembershipAsync(Guid actorId, Guid userId, Guid storeId, string? role,
        CancellationToken cancellationToken)
    {
        var auditId = Guid.NewGuid();
        MembershipChange? previousAttempt = null;
        return db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var attempt = new RetailFlowDbContext(options);
            await using var transaction = await attempt.Database.BeginTransactionAsync(token);
            // Serialize this user's membership writes, including concurrent first grants.
            var user = await attempt.Database.SqlQuery<int>($"SELECT 1 FROM retailflow.users WHERE id = {userId} FOR NO KEY UPDATE")
                .ToListAsync(token);
            var store = await attempt.Database.SqlQuery<int>($"SELECT 1 FROM retailflow.stores WHERE id = {storeId} FOR KEY SHARE")
                .ToListAsync(token);
            if (user.Count == 0 || store.Count == 0)
            {
                return new MembershipChange(MembershipChangeStatus.Missing);
            }

            if (previousAttempt is not null && await attempt.AccessAudit.AnyAsync(entry => entry.Id == auditId, token))
            {
                return previousAttempt;
            }

            var grant = await attempt.StoreMemberships.SingleOrDefaultAsync(row => row.UserId == userId && row.StoreId == storeId, token);
            if (role is null && (grant is null || grant.RevokedAt is not null))
            {
                return new MembershipChange(MembershipChangeStatus.Revoked);
            }

            if (grant is not null && grant.RevokedAt is null && grant.Role == role)
            {
                return new MembershipChange(MembershipChangeStatus.Existing, ToGrant(grant));
            }

            var timestamp = DateTime.UtcNow;
            timestamp = timestamp.AddTicks(-(timestamp.Ticks % TimeSpan.TicksPerMicrosecond));
            var lastChange = grant?.RevokedAt ?? grant?.GrantedAt;
            if (lastChange > timestamp)
            {
                timestamp = lastChange.Value;
            }

            var previousRole = grant?.Role;
            string action;
            MembershipChange outcome;
            if (role is null)
            {
                grant!.RevokedAt = timestamp;
                action = "membership.revoke";
                outcome = new MembershipChange(MembershipChangeStatus.Revoked);
            }
            else if (grant is null)
            {
                grant = new StoreMembership { UserId = userId, StoreId = storeId, Role = role, GrantedAt = timestamp };
                attempt.StoreMemberships.Add(grant);
                action = "membership.grant";
                outcome = new MembershipChange(MembershipChangeStatus.Created, ToGrant(grant));
            }
            else
            {
                action = grant.RevokedAt is null ? "membership.update" : "membership.reactivate";
                grant.Role = role;
                grant.GrantedAt = timestamp;
                grant.RevokedAt = null;
                outcome = new MembershipChange(MembershipChangeStatus.Existing, ToGrant(grant));
            }

            if (role is not null && await attempt.PendingAccess.FindAsync([userId], token) is { } pending)
            {
                attempt.PendingAccess.Remove(pending);
                attempt.AccessAudit.Add(Audit(actorId, userId, "user.approve", timestamp, storeId));
            }
            attempt.AccessAudit.Add(Audit(actorId, userId, action, timestamp, storeId,
                JsonSerializer.Serialize(new { previousRole, role }), auditId));
            await attempt.SaveChangesAsync(token);
            previousAttempt = outcome;
            await transaction.CommitAsync(token);
            return outcome;
        }, cancellationToken);
    }

    private static StoreGrant ToGrant(StoreMembership grant) => new(grant.UserId, grant.StoreId, grant.Role, grant.GrantedAt);

    public async Task<UserProvisioningResult> ProvisionAsync(Guid actorId, string issuer, string subject,
        IReadOnlyList<InitialStoreMembership> memberships, DateTime createdAt, CancellationToken cancellationToken)
    {
        var storeIds = memberships.Select(membership => membership.StoreId).ToArray();
        if (storeIds.Length > 0 && await db.Stores.CountAsync(store => storeIds.Contains(store.Id), cancellationToken) != storeIds.Length)
        {
            return new(UserProvisioningStatus.StoreNotFound);
        }

        var user = new UserAccount { Id = Guid.NewGuid(), IdentityIssuer = issuer, IdentitySubject = subject, CreatedAt = createdAt };
        db.UserAccounts.Add(user);
        db.AccessAudit.Add(Audit(actorId, user.Id, "user.provision", createdAt));
        foreach (var membership in memberships)
        {
            db.StoreMemberships.Add(new StoreMembership
            {
                UserId = user.Id,
                StoreId = membership.StoreId,
                Role = membership.Role,
                GrantedAt = createdAt
            });
            db.AccessAudit.Add(Audit(actorId, user.Id, "membership.grant", createdAt, membership.StoreId,
                JsonSerializer.Serialize(new { role = membership.Role })));
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
        { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "uq_users_identity" })
        {
            return new(UserProvisioningStatus.DuplicateIdentity);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
        { SqlState: PostgresErrorCodes.ForeignKeyViolation, ConstraintName: "fk_store_memberships_stores" or "fk_access_audit_store" })
        {
            return new(UserProvisioningStatus.StoreNotFound);
        }

        var grants = memberships.OrderBy(membership => membership.StoreId)
            .Select(membership => new StoreGrant(user.Id, membership.StoreId, membership.Role, createdAt)).ToArray();
        return new(UserProvisioningStatus.Created, new AdminUserDetails(user.Id, false, createdAt, null, issuer, subject, grants));
    }

    private static StorePermissions[] ToPermissionList(StorePermissions permissions) => Enum.GetValues<StorePermissions>()
        .Where(permission => permission != StorePermissions.None && (permissions & permission) == permission).ToArray();

    private static AccessAuditEntry Audit(Guid actorId, Guid userId, string action, DateTime occurredAt, Guid? storeId = null,
        string details = "{}", Guid? id = null) => new()
        {
            Id = id ?? Guid.NewGuid(),
            ActorUserId = actorId,
            TargetUserId = userId,
            StoreId = storeId,
            Action = action,
            Outcome = "succeeded",
            Details = details,
            OccurredAt = occurredAt
        };
}
