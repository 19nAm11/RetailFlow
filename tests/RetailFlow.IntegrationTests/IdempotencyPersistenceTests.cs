using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using Xunit;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
[Trait("Category", "PostgreSql")]
public sealed class IdempotencyPersistenceTests(PostgreSqlTestDatabase database)
{
    private static readonly DateTime CreatedAt = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SimultaneousClaimsExecuteOnceAndReplayOrConflict(bool identical) =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var observer = new RetailFlowDbContext(options);
            var scope = await SeedScopeAsync(observer, cancellationToken);
            var hash = SHA256.HashData("first-payload"u8);
            var contenderHash = identical ? hash : SHA256.HashData("different-payload"u8);
            var executor = new IdempotencyExecutor(options);
            var firstClaimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finishFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var response = new IdempotencyResponse(202, "{ \"accepted\" : true }");
            var executions = 0;

            var first = executor.ExecuteAsync(scope, hash, async (db, token) =>
            {
                Interlocked.Increment(ref executions);
                db.OutboxEvents.Add(InventoryEvent(scope.StoreId));
                firstClaimed.SetResult();
                await finishFirst.Task.WaitAsync(token);
                return response;
            }, cancellationToken);

            Task<IdempotencyResult>? second = null;
            try
            {
                await firstClaimed.Task.WaitAsync(cancellationToken);
                second = executor.ExecuteAsync(scope, contenderHash, (db, _) =>
                {
                    Interlocked.Increment(ref executions);
                    db.OutboxEvents.Add(InventoryEvent(scope.StoreId));
                    return Task.FromResult(response);
                }, cancellationToken);
                await PostgreSqlTestDatabase.WaitForBlockedStatementsAsync(observer, "INSERT INTO retailflow.idempotency_records", cancellationToken);
                Assert.False(second.IsCompleted);
            }
            finally
            {
                finishFirst.TrySetResult();
                await first;
                if (second is not null)
                {
                    await second;
                }
            }

            var winner = await first;
            var contender = await second!;
            Assert.Equal(IdempotencyOutcome.Executed, winner.Outcome);
            Assert.Equal(identical ? IdempotencyOutcome.Replayed : IdempotencyOutcome.Conflict, contender.Outcome);
            Assert.Equal(identical ? response : null, contender.Response);
            Assert.Equal(1, executions);
            Assert.Equal(1, await observer.OutboxEvents.CountAsync(cancellationToken));
            var record = await observer.IdempotencyRecords.SingleAsync(cancellationToken);
            Assert.Equal(hash, record.RequestHash);
            Assert.Equal("completed", record.Status);
            Assert.Equal(response.JsonBody, record.ResponseBody);
            Assert.True(record.CompletedAtUtc >= record.CreatedAtUtc);
        });

    [Fact]
    public Task FailedWorkRollsBackTheClaimAndItsDatabaseEffects() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var observer = new RetailFlowDbContext(options);
            var scope = await SeedScopeAsync(observer, cancellationToken);
            var executor = new IdempotencyExecutor(options);

            await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(scope, SHA256.HashData("first"u8),
                async (db, token) =>
                {
                    db.OutboxEvents.Add(InventoryEvent(scope.StoreId));
                    await db.SaveChangesAsync(token);
                    throw new InvalidOperationException("The operation failed.");
                }, cancellationToken));
            Assert.False(await observer.IdempotencyRecords.AnyAsync(cancellationToken));
            Assert.False(await observer.OutboxEvents.AnyAsync(cancellationToken));

            var result = await executor.ExecuteAsync(scope, SHA256.HashData("corrected"u8),
                (_, _) => Task.FromResult(new IdempotencyResponse(204)), cancellationToken);

            Assert.Equal(IdempotencyOutcome.Executed, result.Outcome);
            Assert.Equal(new IdempotencyResponse(204), result.Response);
            Assert.Equal(1, await observer.IdempotencyRecords.CountAsync(cancellationToken));
        });

    [Fact]
    public Task TheSameKeyIsIndependentAcrossActorsStoresOperationsAndCase() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var scope = await SeedScopeAsync(db, cancellationToken);
            var otherUser = CreateUser("other-user");
            var otherStore = new Store(Guid.NewGuid(), "STORE-02", "Other Store", "Tampa", "FL", "US", CreatedAt);
            db.AddRange(otherUser, otherStore);
            await db.SaveChangesAsync(cancellationToken);
            var executor = new IdempotencyExecutor(options);
            var scopes = new[]
            {
                scope,
                scope with { ActorUserId = otherUser.Id },
                scope with { StoreId = otherStore.Id },
                scope with { Operation = "tests.other" },
                scope with { Key = scope.Key.ToUpperInvariant() }
            };

            foreach (var entry in scopes)
            {
                var result = await executor.ExecuteAsync(entry, SHA256.HashData("payload"u8),
                    (_, _) => Task.FromResult(new IdempotencyResponse(204)), cancellationToken);
                Assert.Equal(IdempotencyOutcome.Executed, result.Outcome);
            }

            Assert.Equal(scopes.Length, await db.IdempotencyRecords.CountAsync(cancellationToken));
        });

    [Fact]
    public Task OrderCreationReplaysTheOriginalOrderReferenceAndChecksItsOwner() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var scope = (await SeedScopeAsync(db, cancellationToken)) with { Operation = OrderCreationRequestHash.Operation };
            var otherUser = CreateUser("other-user");
            var product = new Product(Guid.NewGuid(), "SKU-01", "Product", null, 1m, CreatedAt);
            db.AddRange(otherUser, product, new InventoryBalance(scope.StoreId, product.Id, CreatedAt, onHand: 5));
            await db.SaveChangesAsync(cancellationToken);
            var orderId = Guid.NewGuid();
            var hash = OrderCreationRequestHash.Compute([(product.Id, 1)]);
            var executor = new IdempotencyExecutor(options);
            var original = await executor.ExecuteAsync(scope, hash, (work, _) =>
            {
                work.Orders.Add(new Order(orderId, scope.StoreId, scope.ActorUserId, CreatedAt, CreatedAt.AddMinutes(15),
                    [new OrderItem(product.Id, 1, product.UnitPrice)]));
                return Task.FromResult(new IdempotencyResponse(201, OrderId: orderId));
            }, cancellationToken);
            var replay = await executor.ExecuteAsync(scope, hash, (_, _) => throw new InvalidOperationException("Replay ran work."), cancellationToken);
            Assert.Equal(IdempotencyOutcome.Executed, original.Outcome);
            Assert.Equal(IdempotencyOutcome.Replayed, replay.Outcome);
            Assert.Equal(new IdempotencyResponse(201, OrderId: orderId), replay.Response);

            var wrongOwner = await Assert.ThrowsAsync<PostgresException>(() => executor.ExecuteAsync(
                scope with { ActorUserId = otherUser.Id }, hash,
                (_, _) => Task.FromResult(new IdempotencyResponse(201, OrderId: orderId)), cancellationToken));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, wrongOwner.SqlState);
            Assert.Equal("fk_idempotency_records_orders", wrongOwner.ConstraintName);
            Assert.Equal(1, await db.IdempotencyRecords.CountAsync(cancellationToken));
        });

    [Fact]
    public Task PostgreSqlRejectsCommittingAnIncompleteClaim() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var scope = await SeedScopeAsync(db, cancellationToken);
            var hash = SHA256.HashData("payload"u8);

            var failure = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO retailflow.idempotency_records (actor_user_id, store_id, operation, idempotency_key, request_hash, status)
                VALUES ({scope.ActorUserId}, {scope.StoreId}, {scope.Operation}, {scope.Key}, {hash}, 'processing');
                """, cancellationToken));

            Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
            Assert.Equal("tr_idempotency_records_complete_on_commit", failure.ConstraintName);
            Assert.False(await db.IdempotencyRecords.AnyAsync(cancellationToken));
        });

    [Fact]
    public Task UpgradePreservesBothHistoricalStoreReplaysAndRejectsAThirdStore() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync("20261210072138_AddOrderReservedEvent", ct);
            var caller = CreateUser("historical-buyer");
            var stores = new[]
            {
                new Store(Guid.NewGuid(), "STORE-01", "Store One", "Tampa", "FL", "US", CreatedAt),
                new Store(Guid.NewGuid(), "STORE-02", "Store Two", "Tampa", "FL", "US", CreatedAt),
                new Store(Guid.NewGuid(), "STORE-03", "Store Three", "Tampa", "FL", "US", CreatedAt)
            };
            var product = new Product(Guid.NewGuid(), "SKU-01", "Product", null, 1m, CreatedAt);
            db.AddRange(caller, product);
            db.Stores.AddRange(stores);
            db.Inventory.AddRange(stores.Select(store => new InventoryBalance(store.Id, product.Id, CreatedAt, onHand: 5)));
            await db.SaveChangesAsync(ct);

            var executor = new IdempotencyExecutor(options);
            var hash = OrderCreationRequestHash.Compute([(product.Id, 1)]);
            var original = new Dictionary<Guid, Guid>();
            foreach (var store in stores.Take(2))
            {
                var orderId = Guid.NewGuid();
                original.Add(store.Id, orderId);
                var created = await executor.ExecuteAsync(Scope(store), hash, (work, _) =>
                {
                    work.Orders.Add(new Order(orderId, store.Id, caller.Id, CreatedAt, CreatedAt.AddMinutes(15),
                        [new OrderItem(product.Id, 1, product.UnitPrice)]));
                    return Task.FromResult(new IdempotencyResponse(201, OrderId: orderId));
                }, ct);
                Assert.Equal(IdempotencyOutcome.Executed, created.Outcome);
            }

            await db.Database.MigrateAsync(ct);

            foreach (var store in stores.Take(2))
            {
                var replay = await executor.ExecuteAsync(Scope(store), hash,
                    (_, _) => throw new InvalidOperationException("Historic replay attempted another order."), ct);
                Assert.Equal(IdempotencyOutcome.Replayed, replay.Outcome);
                Assert.Equal(original[store.Id], replay.Response?.OrderId);
            }

            var conflict = await executor.ExecuteAsync(Scope(stores[2]), hash,
                (_, _) => throw new InvalidOperationException("A third store attempted another order."), ct);
            Assert.Equal(IdempotencyOutcome.Conflict, conflict.Outcome);
            var records = await db.IdempotencyRecords.AsNoTracking().ToListAsync(ct);
            Assert.Equal(2, records.Count);
            Assert.Single(records, record => record.IsLegacyStoreBinding);

            IdempotencyScope Scope(Store store) =>
                new(caller.Id, store.Id, OrderCreationRequestHash.Operation, "historical-key");
        });

    private static async Task<IdempotencyScope> SeedScopeAsync(RetailFlowDbContext db, CancellationToken cancellationToken)
    {
        await db.Database.MigrateAsync(cancellationToken);
        var user = CreateUser("idempotency-user");
        var store = new Store(Guid.NewGuid(), "STORE-01", "Store", "Tampa", "FL", "US", CreatedAt);
        db.AddRange(user, store);
        await db.SaveChangesAsync(cancellationToken);
        return new IdempotencyScope(user.Id, store.Id, "tests.record", "key-01");
    }

    private static UserAccount CreateUser(string subject) => new()
    {
        Id = Guid.NewGuid(),
        IdentityIssuer = "https://identity.invalid",
        IdentitySubject = subject,
        CreatedAt = CreatedAt
    };

    private static OutboxEvent InventoryEvent(Guid storeId) => new()
    {
        EventId = Guid.NewGuid(),
        AggregateId = storeId,
        StoreId = storeId,
        EventType = "inventory.adjusted",
        SchemaVersion = 1,
        Payload = "{}",
        CreatedAtUtc = CreatedAt,
        DispatchAfterAtUtc = CreatedAt
    };
}
