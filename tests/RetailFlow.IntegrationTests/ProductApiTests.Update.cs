using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class ProductApiTests
{
    private const string ActiveProductConstraint = "ck_product_active_for_reservation";
    private static readonly DateTime ProductCreatedAt = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public Task PatchChangesOnlySuppliedFieldsAndReturnsCurrentProduct() => RunAsync(async (db, api, ct) =>
    {
        var product = new Product(Guid.NewGuid(), "PATCH-001", "Original", "Existing description", 4.00m, ProductCreatedAt);
        db.Products.Add(product);
        await db.SaveChangesAsync(ct);
        var path = $"{Products}/{product.Id}";
        var token = api.Token("admin");

        using var nameEdit = await api.SendAsync(HttpMethod.Patch, path, JsonContent.Create(new { name = " Updated " }), token, ct);
        Assert.Equal(HttpStatusCode.OK, nameEdit.StatusCode);
        using var named = JsonDocument.Parse(await nameEdit.Content.ReadAsStringAsync(ct));
        Assert.Equal("Updated", named.RootElement.GetProperty("name").GetString());
        Assert.Equal("Existing description", named.RootElement.GetProperty("description").GetString());
        Assert.Equal(4.00m, named.RootElement.GetProperty("unitPrice").GetDecimal());
        Assert.True(named.RootElement.GetProperty("isActive").GetBoolean());

        var changes = new { description = (string?)null, unitPrice = 0m, isActive = false };
        using var updated = await api.SendAsync(HttpMethod.Patch, path, JsonContent.Create(changes), token, ct);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.True(updated.Headers.CacheControl?.NoStore);
        using var json = JsonDocument.Parse(await updated.Content.ReadAsStringAsync(ct));
        var body = json.RootElement;
        Assert.Equal(product.Id, body.GetProperty("id").GetGuid());
        Assert.Equal("PATCH-001", body.GetProperty("sku").GetString());
        Assert.Equal("USD", body.GetProperty("currency").GetString());
        Assert.Equal("Updated", body.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("description").ValueKind);
        Assert.Equal(0m, body.GetProperty("unitPrice").GetDecimal());
        Assert.False(body.GetProperty("isActive").GetBoolean());
        Assert.Equal(ProductCreatedAt, body.GetProperty("createdAt").GetDateTime());
        Assert.True(body.GetProperty("updatedAt").GetDateTime() > ProductCreatedAt);

        using var repeat = await api.SendAsync(HttpMethod.Patch, path, JsonContent.Create(changes), token, ct);
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        using var repeated = JsonDocument.Parse(await repeat.Content.ReadAsStringAsync(ct));
        using var detail = await api.SendAsync(HttpMethod.Get, path, null, token, ct);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        using var current = JsonDocument.Parse(await detail.Content.ReadAsStringAsync(ct));
        Assert.True(JsonElement.DeepEquals(body, repeated.RootElement));
        Assert.True(JsonElement.DeepEquals(body, current.RootElement));
    });

    [Fact]
    public Task PatchRejectsUnauthorizedInvalidAndMissingTargetsWithoutChangingTheProduct() => RunAsync(async (db, api, ct) =>
    {
        var product = new Product(Guid.NewGuid(), "PATCH-001", "Original", "Description", 4m, ProductCreatedAt);
        db.AddRange(product, Account("staff"));
        await db.SaveChangesAsync(ct);
        var path = $"{Products}/{product.Id}";
        var token = api.Token("admin");
        var patch = new { isActive = false };

        using var anonymous = await api.SendAsync(HttpMethod.Patch, path, JsonContent.Create(patch), null, ct);
        using var unsigned = await AssertProblemAsync(anonymous, HttpStatusCode.Unauthorized, "authentication-required", ct);
        foreach (var denied in new[] { api.Token("staff"), api.Token("admin", mfa: false) })
        {
            using var response = await api.SendAsync(HttpMethod.Patch, path, JsonContent.Create(patch), denied, ct);
            using var problem = await AssertProblemAsync(response, HttpStatusCode.Forbidden, "forbidden", ct);
        }

        foreach (var input in new object[]
                 {
                     new { }, new { name = " ", isActive = false }, new { name = (string?)null, isActive = false },
                     new { description = new string('x', Product.MaxDescriptionLength + 1) }, new { name = "Valid", unitPrice = -1m },
                     new { unitPrice = 1.001m }, new { unitPrice = Product.MaxUnitPrice + 0.01m }, new { unitPrice = (decimal?)null },
                     new { unitPrice = "1.00" }, new { isActive = (bool?)null }, new { isActive = 1 },
                     new { sku = "RENAME" }, new { currency = "EUR" }, new { id = Guid.NewGuid() }, new { createdAt = ProductCreatedAt }
                 })
        {
            using var response = await api.SendAsync(HttpMethod.Patch, path, JsonContent.Create(input), token, ct);
            using var problem = await AssertProblemAsync(response, HttpStatusCode.BadRequest, "validation-failed", ct);
        }

        using var missing = await api.SendAsync(HttpMethod.Patch, $"{Products}/{Guid.NewGuid()}", JsonContent.Create(patch), token, ct);
        using var missingProblem = await AssertProblemAsync(missing, HttpStatusCode.NotFound, "not-found", ct);
        var persisted = await db.Products.AsNoTracking().SingleAsync(ct);
        Assert.Equal(("Original", "Description", 4m, true, ProductCreatedAt),
            (persisted.Name, persisted.Description, persisted.UnitPrice, persisted.IsActive, persisted.UpdatedAtUtc));
    });

    [Fact]
    public Task OverlappingPatchesFromTheSameVersionReturnOneConflict() => RunAsync(async (db, api, ct) =>
    {
        var product = ListProduct("PATCH-001", "Original");
        db.Products.Add(product);
        await db.SaveChangesAsync(ct);
        var path = $"{Products}/{product.Id}";
        var token = api.Token("admin");
        var results = await Task.WhenAll(
            api.SendAsync(HttpMethod.Patch, path, JsonContent.Create(new { name = "First", unitPrice = 9m }), token, ct),
            api.SendAsync(HttpMethod.Patch, path, JsonContent.Create(new { name = "Second", isActive = false }), token, ct));
        using var first = results[0];
        using var second = results[1];
        var winner = Assert.Single(results, result => result.StatusCode == HttpStatusCode.OK);
        var rejected = Assert.Single(results, result => result.StatusCode == HttpStatusCode.Conflict);
        using var problem = await AssertProblemAsync(rejected, HttpStatusCode.Conflict, "product-update-conflict", ct);
        var current = await db.Products.AsNoTracking().SingleAsync(ct);
        Assert.Equal(winner == first ? ("First", 9m, true) : ("Second", product.UnitPrice, false),
            (current.Name, current.UnitPrice, current.IsActive));
    }, new ConcurrentProductUpdates());

    [Theory]
    [InlineData(OrderStatus.Confirmed)]
    [InlineData(OrderStatus.Cancelled)]
    [InlineData(OrderStatus.Expired)]
    public Task InactiveProductKeepsExistingReservationsAndOrderPrices(OrderStatus outcome) => RunAsync(async (db, api, ct) =>
    {
        var (store, product, balance, order) = await SeedProductOrderAsync(db, ct);
        var path = $"{Products}/{product.Id}";
        var token = api.Token("admin");
        using var disable = await api.SendAsync(HttpMethod.Patch, path, JsonContent.Create(new { isActive = false, unitPrice = 9.99m }), token, ct);
        Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
        var pending = await db.StockReservations.AsNoTracking().SingleAsync(ct);
        Assert.Equal(StockReservationState.Active, pending.State);
        Assert.Equal(order.ExpiresAtUtc, pending.ExpiresAtUtc);
        Assert.Equal(3, (await db.Inventory.AsNoTracking().SingleAsync(ct)).Reserved);

        var decision = outcome == OrderStatus.Expired ? order.ExpiresAtUtc : ProductCreatedAt.AddMinutes(1);
        if (outcome == OrderStatus.Confirmed)
        {
            order.Confirm(order.CreatedByUserId, decision);
            balance.ApplyMovement(Guid.NewGuid(), InventoryMovementKind.Confirm, 3, null, Guid.NewGuid(), decision, order.CreatedByUserId);
        }
        else if (outcome == OrderStatus.Cancelled)
        {
            order.Cancel(order.CreatedByUserId, decision);
            balance.ApplyMovement(Guid.NewGuid(), InventoryMovementKind.Release, 3, null, Guid.NewGuid(), decision, order.CreatedByUserId);
        }
        else
        {
            order.Expire(decision);
            balance.ApplyMovement(Guid.NewGuid(), InventoryMovementKind.Release, 3, null, Guid.NewGuid(), decision, workerName: "expiry-worker");
        }

        await db.SaveChangesAsync(ct);
        var closed = await db.StockReservations.AsNoTracking().SingleAsync(ct);
        Assert.Equal(outcome == OrderStatus.Confirmed ? StockReservationState.Consumed : StockReservationState.Released, closed.State);
        Assert.Equal((outcome == OrderStatus.Confirmed ? 7 : 10, 0), (balance.OnHand, balance.Reserved));
        Assert.Equal(decision, closed.ClosedAtUtc);

        using var history = await api.SendAsync(HttpMethod.Get, $"/api/v1/stores/{store.Id}/orders/{order.Id}", null, token, ct);
        Assert.Equal(HttpStatusCode.OK, history.StatusCode);
        using var json = JsonDocument.Parse(await history.Content.ReadAsStringAsync(ct));
        Assert.Equal(12m, json.RootElement.GetProperty("totalAmount").GetDecimal());
        var line = Assert.Single(json.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(product.Id, line.GetProperty("productId").GetGuid());
        Assert.Equal(4m, line.GetProperty("unitPrice").GetDecimal());
    });

    [Fact]
    public Task AnInactiveLineRollsBackTheEntireOrderAndReactivationAllowsNewReservations() => RunAsync(async (db, api, ct) =>
    {
        var (store, product, _, original) = await SeedProductOrderAsync(db, ct);
        var other = ListProduct("MIXED-002", "Other product");
        db.AddRange(other, new InventoryBalance(store.Id, other.Id, ProductCreatedAt, onHand: 8));
        await db.SaveChangesAsync(ct);
        var path = $"{Products}/{product.Id}";
        var token = api.Token("admin");
        using var disable = await api.SendAsync(HttpMethod.Patch, path, JsonContent.Create(new { isActive = false, unitPrice = 9m }), token, ct);
        Assert.Equal(HttpStatusCode.OK, disable.StatusCode);

        var price = await db.Products.Where(item => item.Id == product.Id).Select(item => item.UnitPrice).SingleAsync(ct);
        var balances = await db.Inventory.ToListAsync(ct);
        AddMixedOrder(balances, price);
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(ct));
        AssertActiveProductFailure(Assert.IsType<PostgresException>(error.InnerException));
        db.ChangeTracker.Clear();
        Assert.Equal(original.Id, (await db.Orders.AsNoTracking().SingleAsync(ct)).Id);
        Assert.Equal(original.Id, (await db.StockReservations.AsNoTracking().SingleAsync(ct)).OrderId);
        balances = await db.Inventory.ToListAsync(ct);
        Assert.Equal(3, balances.Single(balance => balance.ProductId == product.Id).Reserved);
        Assert.Equal(0, balances.Single(balance => balance.ProductId == other.Id).Reserved);

        using var reactivate = await api.SendAsync(HttpMethod.Patch, path, JsonContent.Create(new { isActive = true }), token, ct);
        Assert.Equal(HttpStatusCode.OK, reactivate.StatusCode);
        var newOrder = AddMixedOrder(balances, price);
        await db.SaveChangesAsync(ct);
        Assert.Equal(2, await db.StockReservations.CountAsync(reservation => reservation.OrderId == newOrder.Id, ct));
        Assert.Equal(9m, newOrder.Items.Single(line => line.ProductId == product.Id).UnitPrice);

        Order AddMixedOrder(List<InventoryBalance> stock, decimal unitPrice)
        {
            var now = ProductCreatedAt.AddMinutes(1);
            var order = new Order(Guid.NewGuid(), store.Id, original.CreatedByUserId, now, now.AddMinutes(15),
                [new OrderItem(other.Id, 1, other.UnitPrice), new OrderItem(product.Id, 1, unitPrice)]);
            db.Orders.Add(order);
            foreach (var balance in stock)
            {
                balance.SetQuantities(balance.OnHand, balance.Reserved + 1, now);
                db.StockReservations.Add(new StockReservation(order, balance));
            }

            return order;
        }
    });

    [Fact]
    public Task ReservationInsertWaitsForRacingDeactivationAndReserveMovementsAreRejected() => RunAsync(async (db, _, ct) =>
    {
        var (store, product, balance, existing) = await SeedProductOrderAsync(db, ct);
        var order = new Order(Guid.NewGuid(), store.Id, existing.CreatedByUserId, ProductCreatedAt, ProductCreatedAt.AddMinutes(15),
            [new OrderItem(product.Id, 1, 4m)]);
        var creationEvent = new OutboxEvent
        {
            EventId = Guid.NewGuid(),
            AggregateId = order.Id,
            StoreId = store.Id,
            OrderId = order.Id,
            EventType = "order.created",
            SchemaVersion = 1,
            Payload = "{}",
            CreatedAtUtc = ProductCreatedAt,
            DispatchAfterAtUtc = ProductCreatedAt
        };
        db.AddRange(order, creationEvent);
        await db.SaveChangesAsync(ct);

        await using var writer = new NpgsqlConnection(db.Database.GetConnectionString());
        await using var intake = new NpgsqlConnection(db.Database.GetConnectionString());
        await writer.OpenAsync(ct);
        await intake.OpenAsync(ct);
        await using var transaction = await writer.BeginTransactionAsync(ct);
        await using var disable = new NpgsqlCommand("UPDATE retailflow.products SET is_active = false WHERE id = $1", writer, transaction);
        disable.Parameters.AddWithValue(product.Id);
        Assert.Equal(1, await disable.ExecuteNonQueryAsync(ct));

        await using var reserve = new NpgsqlCommand("INSERT INTO retailflow.stock_reservations (order_id, store_id, product_id) VALUES ($1, $2, $3)", intake);
        reserve.Parameters.AddWithValue(order.Id);
        reserve.Parameters.AddWithValue(store.Id);
        reserve.Parameters.AddWithValue(product.Id);
        var pending = reserve.ExecuteNonQueryAsync(ct);
        await using var probe = new NpgsqlCommand("SELECT pg_backend_pid() = ANY(pg_blocking_pids($1))", writer, transaction);
        probe.Parameters.AddWithValue(intake.ProcessID);
        var blocked = false;
        for (var attempt = 0; attempt < 100 && !pending.IsCompleted; attempt++)
        {
            if (await probe.ExecuteScalarAsync(ct) is true)
            {
                blocked = true;
                break;
            }

            await Task.Delay(25, ct);
        }

        await transaction.CommitAsync(ct);
        AssertActiveProductFailure(await Assert.ThrowsAsync<PostgresException>(() => pending));
        Assert.True(blocked, "Expected the new reservation to wait for the product row lock.");

        balance.ApplyMovement(Guid.NewGuid(), InventoryMovementKind.Reserve, 1, null, Guid.NewGuid(), ProductCreatedAt,
            order.CreatedByUserId, orderId: order.Id, eventId: creationEvent.EventId);
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(ct));
        AssertActiveProductFailure(Assert.IsType<PostgresException>(error.InnerException));
        Assert.Equal(existing.Id, (await db.StockReservations.AsNoTracking().SingleAsync(ct)).OrderId);
        Assert.False(await db.InventoryMovements.AnyAsync(ct));
        Assert.Equal(3, (await db.Inventory.AsNoTracking().SingleAsync(ct)).Reserved);
    });

    private static async Task<(Store Store, Product Product, InventoryBalance Balance, Order Order)> SeedProductOrderAsync(
        RetailFlowDbContext db, CancellationToken ct)
    {
        var actor = Account("order-staff");
        var store = new Store(Guid.NewGuid(), "PRODUCT-ORDER", "North", "Tampa", null, "US", ProductCreatedAt);
        var product = new Product(Guid.NewGuid(), "ORDER-001", "Original", "Description", 4m, ProductCreatedAt);
        var balance = new InventoryBalance(store.Id, product.Id, ProductCreatedAt, onHand: 10, reserved: 3);
        var order = new Order(Guid.NewGuid(), store.Id, actor.Id, ProductCreatedAt, ProductCreatedAt.AddMinutes(15),
            [new OrderItem(product.Id, 3, product.UnitPrice)]);
        db.AddRange(actor, store, product, balance, order, new StockReservation(order, balance));
        await db.SaveChangesAsync(ct);
        return (store, product, balance, order);
    }

    private static void AssertActiveProductFailure(PostgresException error)
    {
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal(ActiveProductConstraint, error.ConstraintName);
    }

    private sealed class ConcurrentProductUpdates : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _bothReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrivals;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("UPDATE retailflow.products SET", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref _arrivals) == 2)
                {
                    _bothReady.TrySetResult();
                }

                await _bothReady.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            }

            return result;
        }
    }
}
