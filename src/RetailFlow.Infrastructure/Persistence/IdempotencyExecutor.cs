using System.Data;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Application.Idempotency;
using RetailFlow.Application.Orders;

namespace RetailFlow.Infrastructure.Persistence;

public readonly record struct IdempotencyScope(Guid ActorUserId, Guid StoreId, string Operation, string Key)
{
    public const int MaxOperationLength = 64;
    public const int MaxKeyLength = IdempotencyKey.MaxLength;
}

public sealed record IdempotencyResponse(int StatusCode, string? JsonBody = null, Guid? OrderId = null);

public enum IdempotencyOutcome
{
    Executed,
    Replayed,
    Conflict
}

public sealed record IdempotencyResult(IdempotencyOutcome Outcome, IdempotencyResponse? Response);

public sealed class IdempotencyExecutor(DbContextOptions<RetailFlowDbContext> options)
{
    public async Task<IdempotencyResult> ExecuteAsync(IdempotencyScope scope, ReadOnlyMemory<byte> requestHash,
        Func<RetailFlowDbContext, CancellationToken, Task<IdempotencyResponse>> execute, CancellationToken cancellationToken = default)
    {
        ValidateScope(scope);
        if (requestHash.Length != SHA256.HashSizeInBytes)
        {
            throw new ArgumentException("A SHA-256 request hash is required.", nameof(requestHash));
        }

        ArgumentNullException.ThrowIfNull(execute);
        var hash = requestHash.ToArray();
        var isOrderCreation = scope.Operation == OrderCreationRequestHash.Operation;
        await using var strategyContext = new RetailFlowDbContext(options);
        return isOrderCreation
            ? await new OrderTransactionStrategy(strategyContext).ExecuteOrderAsync(ExecuteAttemptAsync, cancellationToken)
            : await strategyContext.Database.CreateExecutionStrategy().ExecuteAsync(ExecuteAttemptAsync, cancellationToken);

        async Task<IdempotencyResult> ExecuteAttemptAsync(CancellationToken token)
        {
            await using var db = new RetailFlowDbContext(options);
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            if (isOrderCreation)
            {
                await OrderTransactionStrategy.SetTimeoutsAsync(db, token);
            }

            var claimed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO retailflow.idempotency_records (actor_user_id, store_id, operation, idempotency_key, request_hash, status)
                VALUES ({scope.ActorUserId}, {scope.StoreId}, {scope.Operation}, {scope.Key}, {hash}, 'processing')
                ON CONFLICT DO NOTHING;
                """, token);

            IdempotencyResult result;
            if (claimed == 0)
            {
                // The claim can wait on a concurrent commit. Read its result in a new statement under Read Committed.
                var matches = db.IdempotencyRecords.AsNoTracking().Where(row =>
                    row.ActorUserId == scope.ActorUserId && row.Operation == scope.Operation && row.IdempotencyKey == scope.Key);
                var record = isOrderCreation
                    // A historically committed store-specific binding still replays for its original store.
                    ? await matches.Where(row => !row.IsLegacyStoreBinding || row.StoreId == scope.StoreId)
                        .OrderByDescending(row => row.StoreId == scope.StoreId).FirstAsync(token)
                    : await matches.SingleAsync(row => row.StoreId == scope.StoreId, token);
                result = record.StoreId == scope.StoreId && CryptographicOperations.FixedTimeEquals(hash, record.RequestHash)
                    ? new IdempotencyResult(IdempotencyOutcome.Replayed,
                        new IdempotencyResponse(record.ResponseStatus!.Value, record.ResponseBody, record.OrderId))
                    : new IdempotencyResult(IdempotencyOutcome.Conflict, null);
            }
            else
            {
                var response = await execute(db, token);
                await db.SaveChangesAsync(token);
                var completed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE retailflow.idempotency_records
                    SET status = 'completed', completed_at = greatest(statement_timestamp(), created_at),
                        response_status = {response.StatusCode}, response_body = {response.JsonBody}, order_id = {response.OrderId}
                    WHERE actor_user_id = {scope.ActorUserId} AND store_id = {scope.StoreId}
                        AND operation = {scope.Operation} AND idempotency_key = {scope.Key} AND status = 'processing';
                    """, token);
                if (completed != 1)
                {
                    throw new InvalidOperationException("The idempotency claim could not be completed.");
                }

                result = new IdempotencyResult(IdempotencyOutcome.Executed, response);
            }

            await transaction.CommitAsync(token);
            return result;
        }
    }

    private static void ValidateScope(IdempotencyScope scope)
    {
        if (scope.ActorUserId == Guid.Empty || scope.StoreId == Guid.Empty)
        {
            throw new ArgumentException("The authenticated actor and store are required.", nameof(scope));
        }

        if (scope.Operation is not { Length: > 0 and <= IdempotencyScope.MaxOperationLength } ||
            !char.IsAsciiLetterLower(scope.Operation[0]) ||
            scope.Operation.Any(character => !char.IsAsciiLetterLower(character) && !char.IsAsciiDigit(character)
                && character is not ('.' or '_' or '-')))
        {
            throw new ArgumentException("Use a stable lower-case operation name.", nameof(scope));
        }

        if (!IdempotencyKey.IsValid(scope.Key))
        {
            throw new ArgumentException("Use a 1–128 character ASCII idempotency key.", nameof(scope));
        }
    }
}
