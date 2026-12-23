using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using RetailFlow.Application.Access;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using Xunit;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
[Trait("Category", "PostgreSql")]
public sealed class ApplicationAccessPersistenceTests(PostgreSqlTestDatabase database)
{
    private const string Issuer = "https://identity.invalid/tenant";
    private static readonly DateTime CreatedAt = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime ChangedAt = CreatedAt.AddHours(1);
    private const StorePermissions ManagerPermissions = StorePermissions.StoreRead | StorePermissions.OrderWrite
        | StorePermissions.InventoryWrite | StorePermissions.InventoryAuditRead;
    private const StorePermissions AdminRead = StorePermissions.StoreRead | StorePermissions.InventoryAuditRead;

    [Fact]
    public Task PendingAccessUpgradePreservesOldAccountsAndRejectsOrphans() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync("20261215100258_IndexConfirmedOrderSales", ct);
            var existing = CreateUser("existing");
            db.UserAccounts.Add(existing);
            await db.SaveChangesAsync(ct);
            await db.Database.MigrateAsync(ct);
            Assert.Empty(await db.PendingAccess.ToListAsync(ct));
            var access = await new ApplicationAccessResolver(db).ResolveAsync(Issuer, "existing", cancellationToken: ct);
            Assert.Equal(existing.Id, access?.UserId);
            db.PendingAccess.Add(new PendingAccess { UserId = Guid.NewGuid() });
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(ct));
            Assert.Equal("fk_pending_user_access_users", Assert.IsType<PostgresException>(error.InnerException).ConstraintName);
        });

    [Fact]
    public Task DowngradeCannotDiscardPendingApproval() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(ct);
            var pending = CreateUser("pending");
            db.AddRange(pending, new PendingAccess { UserId = pending.Id });
            await db.SaveChangesAsync(ct);
            var error = await Assert.ThrowsAsync<PostgresException>(() =>
                db.Database.MigrateAsync("20261215100258_IndexConfirmedOrderSales", ct));
            Assert.Equal(PostgresErrorCodes.RaiseException, error.SqlState);
            Assert.Equal(pending.Id, (await db.PendingAccess.SingleAsync(ct)).UserId);
        });

    [Fact]
    public Task UpgradePreservesMembershipRelationshipsAndEnforcesOneGrantPerUserAndStore() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync("20261208195502_AddPersistentIdempotency", cancellationToken);
            var user = CreateUser("staff");
            var first = CreateStore("NORTH");
            var second = CreateStore("SOUTH");
            db.AddRange(user, first, second,
                new StoreMembership { UserId = user.Id, StoreId = first.Id, Role = StoreRoles.Viewer, GrantedAt = CreatedAt, RevokedAt = ChangedAt },
                Grant(user, second, StoreRoles.Associate));
            await db.SaveChangesAsync(cancellationToken);
            await db.Database.MigrateAsync(cancellationToken);

            var memberships = await db.StoreMemberships.AsNoTracking().Include(membership => membership.User)
                .Include(membership => membership.Store).ToListAsync(cancellationToken);
            Assert.Equal(2, memberships.Count);
            Assert.All(memberships, membership => Assert.Equal(user.Id, membership.User.Id));
            Assert.Equal(new[] { "NORTH", "SOUTH" }, memberships.Select(membership => membership.Store.Code).Order());

            var duplicate = await Assert.ThrowsAsync<PostgresException>(() => InsertMembershipAsync(db,
                user.Id, first.Id, StoreRoles.Manager, cancellationToken));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
            Assert.Equal("pk_store_memberships", duplicate.ConstraintName);
        });

    [Fact]
    public Task TheIssuerAndCaseSensitiveSubjectTogetherIdentifyOneUser() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(cancellationToken);
            var local = CreateUser("Subject-01");
            var cased = CreateUser("subject-01");
            var otherIssuer = CreateUser(local.IdentitySubject, "https://other.invalid/tenant");
            db.AddRange(local, cased, otherIssuer);
            await db.SaveChangesAsync(cancellationToken);

            var resolver = new ApplicationAccessResolver(db);
            Assert.Equal(new ApplicationAccess(local.Id, false, StorePermissions.None),
                await resolver.ResolveAsync(Issuer, local.IdentitySubject, cancellationToken: cancellationToken));
            Assert.Equal(cased.Id, (await resolver.ResolveAsync(Issuer, cased.IdentitySubject, cancellationToken: cancellationToken))?.UserId);
            Assert.Equal(otherIssuer.Id, (await resolver.ResolveAsync(otherIssuer.IdentityIssuer, otherIssuer.IdentitySubject,
                cancellationToken: cancellationToken))?.UserId);
            Assert.Null(await resolver.ResolveAsync(Issuer + "/", local.IdentitySubject, cancellationToken: cancellationToken));

            var duplicate = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO retailflow.users (id, identity_issuer, identity_subject, is_admin, created_at)
                VALUES ({Guid.NewGuid()}, {Issuer}, {local.IdentitySubject}, FALSE, {CreatedAt});
                """, cancellationToken));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
            Assert.Equal("uq_users_identity", duplicate.ConstraintName);
        });

    [Theory]
    [InlineData("user", "fk_store_memberships_users")]
    [InlineData("store", "fk_store_memberships_stores")]
    [InlineData("role", "ck_store_memberships_role")]
    public Task PostgreSqlRejectsInvalidMembershipRecords(string invalidField, string constraint) =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(cancellationToken);
            var user = CreateUser("subject");
            var store = CreateStore("NORTH");
            db.AddRange(user, store);
            await db.SaveChangesAsync(cancellationToken);

            var failure = await Assert.ThrowsAsync<PostgresException>(() => InsertMembershipAsync(db,
                invalidField == "user" ? Guid.NewGuid() : user.Id,
                invalidField == "store" ? Guid.NewGuid() : store.Id,
                invalidField == "role" ? "Manager" : StoreRoles.Manager, cancellationToken));
            Assert.Equal(invalidField == "role" ? PostgresErrorCodes.CheckViolation : PostgresErrorCodes.ForeignKeyViolation, failure.SqlState);
            Assert.Equal(constraint, failure.ConstraintName);
        });

    [Theory]
    [InlineData(StoreRoles.Viewer, StorePermissions.StoreRead)]
    [InlineData(StoreRoles.Associate, StorePermissions.StoreRead | StorePermissions.OrderWrite)]
    [InlineData(StoreRoles.Manager, ManagerPermissions)]
    public Task CurrentStoreMembershipDeterminesPermissions(string role, StorePermissions expected) =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(cancellationToken);
            var user = CreateUser("staff");
            var store = CreateStore("NORTH");
            var unassigned = CreateStore("SOUTH");
            var membership = Grant(user, store, role);
            db.AddRange(user, store, unassigned, membership);
            await db.SaveChangesAsync(cancellationToken);
            var resolver = new ApplicationAccessResolver(db);

            Assert.Equal(new ApplicationAccess(user.Id, false, expected), await resolver.ResolveAsync(Issuer,
                user.IdentitySubject, store.Id, cancellationToken: cancellationToken));
            Assert.Equal(new ApplicationAccess(user.Id, false, StorePermissions.None), await resolver.ResolveAsync(Issuer,
                user.IdentitySubject, unassigned.Id, cancellationToken: cancellationToken));

            membership.RevokedAt = ChangedAt;
            await db.SaveChangesAsync(cancellationToken);
            Assert.Equal(new ApplicationAccess(user.Id, false, StorePermissions.None), await resolver.ResolveAsync(Issuer,
                user.IdentitySubject, store.Id, cancellationToken: cancellationToken));
        });

    [Fact]
    public Task DisabledStoresSuspendAssignmentsAndAllowAssuredAdminHistoricalReads() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(cancellationToken);
            var manager = CreateUser("manager");
            var admin = CreateUser("admin", isAdmin: true);
            var store = CreateStore("NORTH");
            var unassigned = CreateStore("SOUTH");
            db.AddRange(manager, admin, store, unassigned, Grant(manager, store, StoreRoles.Manager), Grant(admin, store, StoreRoles.Manager));
            await db.SaveChangesAsync(cancellationToken);
            var resolver = new ApplicationAccessResolver(db);

            Assert.Equal(new ApplicationAccess(admin.Id, true, AdminRead), await resolver.ResolveAsync(Issuer,
                admin.IdentitySubject, unassigned.Id, adminMfaSatisfied: true, cancellationToken: cancellationToken));
            Assert.Equal(new ApplicationAccess(admin.Id, false, StorePermissions.None), await resolver.ResolveAsync(Issuer,
                admin.IdentitySubject, unassigned.Id, cancellationToken: cancellationToken));

            store.SetActive(false, ChangedAt);
            await db.SaveChangesAsync(cancellationToken);
            Assert.Equal(new ApplicationAccess(manager.Id, false, StorePermissions.None), await resolver.ResolveAsync(Issuer,
                manager.IdentitySubject, store.Id, cancellationToken: cancellationToken));
            Assert.Equal(new ApplicationAccess(admin.Id, true, AdminRead), await resolver.ResolveAsync(Issuer,
                admin.IdentitySubject, store.Id, adminMfaSatisfied: true, cancellationToken: cancellationToken));
            Assert.Equal(new ApplicationAccess(admin.Id, true, StorePermissions.None), await resolver.ResolveAsync(Issuer,
                admin.IdentitySubject, Guid.NewGuid(), adminMfaSatisfied: true, cancellationToken: cancellationToken));

            store.SetActive(true, ChangedAt.AddMinutes(1));
            admin.DisabledAt = ChangedAt;
            await db.SaveChangesAsync(cancellationToken);
            Assert.Equal(new ApplicationAccess(manager.Id, false, ManagerPermissions), await resolver.ResolveAsync(Issuer,
                manager.IdentitySubject, store.Id, cancellationToken: cancellationToken));
            Assert.Null(await resolver.ResolveAsync(Issuer, admin.IdentitySubject, store.Id,
                adminMfaSatisfied: true, cancellationToken: cancellationToken));
            Assert.Equal(2, await db.StoreMemberships.CountAsync(cancellationToken));
        });

    [Fact]
    public Task AccountOnlyAccessChecksAccountStateAndMfaWithoutLoadingStores() =>
        database.RunAsync(async (options, ct) =>
        {
            var commands = new List<string>();
            var captured = new DbContextOptionsBuilder<RetailFlowDbContext>(options)
                .AddInterceptors(new CaptureReads(commands)).Options;
            await using var db = new RetailFlowDbContext(captured);
            await db.Database.MigrateAsync(ct);
            var admin = CreateUser("admin", isAdmin: true);
            var staff = CreateUser("staff");
            var store = CreateStore("NORTH");
            db.AddRange(admin, staff, store, Grant(staff, store, StoreRoles.Manager));
            await db.SaveChangesAsync(ct);
            var resolver = new ApplicationAccessResolver(db);

            commands.Clear();
            Assert.Equal(new ApplicationAccess(staff.Id, false, StorePermissions.None),
                await resolver.ResolveAsync(Issuer, staff.IdentitySubject, adminMfaSatisfied: true, cancellationToken: ct));
            var sql = Assert.Single(commands);
            Assert.DoesNotContain("retailflow.stores", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("store_memberships", sql, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(new ApplicationAccess(admin.Id, false, StorePermissions.None),
                await resolver.ResolveAsync(Issuer, admin.IdentitySubject, cancellationToken: ct));
            Assert.Equal(new ApplicationAccess(admin.Id, true, StorePermissions.None),
                await resolver.ResolveAsync(Issuer, admin.IdentitySubject, adminMfaSatisfied: true, cancellationToken: ct));

            admin.DisabledAt = ChangedAt;
            db.PendingAccess.Add(new PendingAccess { UserId = staff.Id });
            await db.SaveChangesAsync(ct);
            Assert.Null(await resolver.ResolveAsync(Issuer, admin.IdentitySubject, adminMfaSatisfied: true, cancellationToken: ct));
            Assert.Null(await resolver.ResolveAsync(Issuer, staff.IdentitySubject, cancellationToken: ct));
            Assert.Null(await resolver.ResolveAsync(Issuer, "unknown", cancellationToken: ct));
        });

    private sealed class CaptureReads(List<string> commands) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private static UserAccount CreateUser(string subject, string issuer = Issuer, bool isAdmin = false) => new()
    {
        Id = Guid.NewGuid(),
        IdentityIssuer = issuer,
        IdentitySubject = subject,
        IsAdmin = isAdmin,
        CreatedAt = CreatedAt
    };

    private static Store CreateStore(string code) => new(Guid.NewGuid(), code, $"Store {code}", "Tampa", "FL", "US", CreatedAt);

    private static StoreMembership Grant(UserAccount user, Store store, string role) => new()
    {
        UserId = user.Id,
        StoreId = store.Id,
        Role = role,
        GrantedAt = CreatedAt
    };

    private static Task<int> InsertMembershipAsync(RetailFlowDbContext db, Guid userId, Guid storeId, string role,
        CancellationToken cancellationToken) => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO retailflow.store_memberships (user_id, store_id, role, granted_at)
            VALUES ({userId}, {storeId}, {role}, {CreatedAt});
            """, cancellationToken);
}
