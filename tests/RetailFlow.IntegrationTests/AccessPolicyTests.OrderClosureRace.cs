using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Theory]
    [InlineData(null, 30)]
    [InlineData(OrderStatus.Confirmed, 10)]
    [InlineData(OrderStatus.Cancelled, 10)]
    public Task ConfirmationAndCancellationRaceCommitsOneTransition(OrderStatus? queuedFirst, int rounds) => RunAsync(async (db, api, ct) =>
    {
        var startingOnHand = 10 + rounds * 3;
        var (storeId, subject) = await SeedOrderCreationAsync(db, ct, onHand: startingOnHand);
        var token = api.Token(subject);
        using var unrelatedCart = await SubmitOrderAsync(api, storeId, token, ct, key: "race-unrelated", lastQuantity: 1);
        Assert.Equal(HttpStatusCode.Created, unrelatedCart.StatusCode);
        var unrelatedOrderId = await ReadOrderIdAsync(unrelatedCart, ct);

        var confirmationWins = 0;
        for (var round = 0; round < rounds; round++)
        {
            using var cart = await SubmitOrderAsync(api, storeId, token, ct, key: $"closure-race-{round}");
            Assert.Equal(HttpStatusCode.Created, cart.StatusCode);
            var orderId = await ReadOrderIdAsync(cart, ct);

            var confirmFirst = queuedFirst switch
            {
                OrderStatus.Confirmed => true,
                OrderStatus.Cancelled => false,
                _ => round % 2 == 0
            };
            var confirmPath = ConfirmRoute(orderId);
            var cancelPath = CancelRoute(orderId);
            var responses = await SendCompetingOrderActionsAsync(db, api, orderId, token,
                confirmFirst ? confirmPath : cancelPath, confirmFirst ? cancelPath : confirmPath, ct,
                queueFirst: queuedFirst.HasValue);
            using var confirmation = responses[confirmFirst ? 0 : 1];
            using var cancellation = responses[confirmFirst ? 1 : 0];
            var confirmed = confirmation.StatusCode == HttpStatusCode.OK;
            var winner = confirmed ? confirmation : cancellation;
            Assert.Equal(HttpStatusCode.OK, winner.StatusCode);
            await AssertOrderProblemAsync(confirmed ? cancellation : confirmation, HttpStatusCode.Conflict, "order-state-conflict", ct);

            var expectedStatus = confirmed ? OrderStatus.Confirmed : OrderStatus.Cancelled;
            if (queuedFirst is { } expectedWinner)
            {
                Assert.Equal(expectedWinner, expectedStatus);
            }

            using var body = JsonDocument.Parse(await winner.Content.ReadAsStringAsync(ct));
            Assert.Equal(confirmed ? "confirmed" : "cancelled", body.RootElement.GetProperty("status").GetString());
            var closedAt = body.RootElement.GetProperty("closedAt").GetDateTime();
            var saved = await db.Orders.AsNoTracking().SingleAsync(row => row.Id == orderId, ct);
            Assert.Equal((expectedStatus, closedAt, saved.CreatedByUserId), (saved.Status, saved.ClosedAtUtc, saved.ClosedByUserId));
            Assert.True(saved.CreatedAtUtc <= closedAt && closedAt < saved.ExpiresAtUtc);

            var beforeFirst = startingOnHand - 2 * confirmationWins;
            var beforeLast = startingOnHand - 3 * confirmationWins;
            var afterFirst = beforeFirst - (confirmed ? 2 : 0);
            var afterLast = beforeLast - (confirmed ? 3 : 0);
            await AssertStockInvariantsAsync(db, ct);
            var balances = await db.Inventory.AsNoTracking().OrderBy(row => row.ProductId).ToArrayAsync(ct);
            Assert.Equal(new[] { (afterFirst, 2, afterFirst - 2), (afterLast, 1, afterLast - 1) },
                balances.Select(row => (row.OnHand, row.Reserved, row.Available)));

            var reservations = await db.StockReservations.AsNoTracking()
                .Where(row => row.OrderId == orderId || row.OrderId == unrelatedOrderId).ToListAsync(ct);
            Assert.Equal(4, reservations.Count);
            var reservationState = confirmed ? StockReservationState.Consumed : StockReservationState.Released;
            Assert.All(reservations.Where(row => row.OrderId == orderId),
                row => Assert.Equal((reservationState, closedAt), (row.State, row.ClosedAtUtc)));
            Assert.All(reservations.Where(row => row.OrderId == unrelatedOrderId),
                row => Assert.Equal((StockReservationState.Active, (DateTime?)null), (row.State, row.ClosedAtUtc)));

            var message = await db.OutboxEvents.AsNoTracking()
                .SingleAsync(row => row.OrderId == orderId && row.EventType != OrderReserved.EventType, ct);
            Assert.Equal((confirmed ? OrderConfirmed.EventType : OrderCancelled.EventType, closedAt), (message.EventType, message.CreatedAtUtc));
            var movements = await db.InventoryMovements.AsNoTracking()
                .Where(row => row.OrderId == orderId && row.Kind != InventoryMovementKind.Reserve)
                .OrderBy(row => row.ProductId).ToArrayAsync(ct);
            var correlationId = Guid.Parse(Assert.Single(winner.Headers.GetValues("X-Correlation-ID")));
            var movementKind = confirmed ? InventoryMovementKind.Confirm : InventoryMovementKind.Release;
            Assert.Equal(new[] { (OrderFirstProduct, beforeFirst, afterFirst, 4, 2), (OrderLastProduct, beforeLast, afterLast, 4, 1) },
                movements.Select(row => (row.ProductId, row.OnHandBefore, row.OnHandAfter, row.ReservedBefore, row.ReservedAfter)));
            Assert.All(movements, row => Assert.Equal((movementKind, message.EventId, correlationId, closedAt),
                (row.Kind, row.EventId, row.CorrelationId, row.OccurredAtUtc)));

            confirmationWins += confirmed ? 1 : 0;
        }

        output.WriteLine("mode={0}, races={1}, confirmed={2}, cancelled={3}",
            queuedFirst?.ToString() ?? "simultaneous", rounds, confirmationWins, rounds - confirmationWins);
    });
}
