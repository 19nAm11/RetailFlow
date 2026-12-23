using RetailFlow.Application.Stores;
using RetailFlow.Domain.Stores;
using Xunit;
using static RetailFlow.Tests.Shared.RetailFixture;

namespace RetailFlow.UnitTests;

public sealed class UpdateStoreTests
{
    [Fact]
    public async Task NormalizedNoOpSkipsTheWriteAndExplicitRegionRemovalDoesNotReactivateTheStore()
    {
        var store = new Store(StoreId, "FL01", "North", "Tampa", "FL", "US", CreatedAt);
        store.SetActive(false, CreatedAt);
        var writer = new StoreWriter(store);
        var update = new UpdateStore(writer);
        var command = new UpdateStoreCommand(StoreId, " North ", null, null, null, HasRegion: false, IsActive: null);

        var unchanged = Assert.IsType<UpdateStoreResult.Success>(await update.ExecuteAsync(command, CancellationToken.None));
        Assert.False(unchanged.Changed);
        Assert.Equal(("FL", CreatedAt, 0), (store.Region, store.UpdatedAtUtc, writer.SaveAttempts));

        var clear = Assert.IsType<UpdateStoreResult.Success>(
            await update.ExecuteAsync(command with { HasRegion = true }, CancellationToken.None));
        Assert.True(clear.Changed);
        Assert.Null(store.Region);
        Assert.Equal(("North", "Tampa", "US", false, 1), (store.Name, store.City, store.CountryCode, store.IsActive, writer.SaveAttempts));
    }

    [Fact]
    public async Task InvalidEditCannotDisableTheStoreAndAConcurrentWriteCannotBeReportedAsSuccess()
    {
        var store = new Store(StoreId, "FL01", "North", "Tampa", "FL", "US", CreatedAt);
        var writer = new StoreWriter(store, acceptsWrite: false);
        var update = new UpdateStore(writer);
        var command = new UpdateStoreCommand(StoreId, "South", null, "USA", null, HasRegion: false, IsActive: false);
        var invalid = Assert.IsType<UpdateStoreResult.Invalid>(await update.ExecuteAsync(command, CancellationToken.None));
        Assert.Equal("countryCode", invalid.Field);
        Assert.Equal(("North", true, CreatedAt, 0), (store.Name, store.IsActive, store.UpdatedAtUtc, writer.SaveAttempts));

        Assert.IsType<UpdateStoreResult.Conflict>(await update.ExecuteAsync(command with { CountryCode = "US" }, CancellationToken.None));
        Assert.Equal(1, writer.SaveAttempts);
    }

    private sealed class StoreWriter(Store store, bool acceptsWrite = true) : IStoreWriter
    {
        public int SaveAttempts { get; private set; }

        public Task<bool> TryAddAsync(Store value, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Store?> FindAsync(Guid storeId, CancellationToken cancellationToken) =>
            Task.FromResult(store.Id == storeId ? store : null);

        public Task<bool> TrySaveUpdateAsync(Store value, CancellationToken cancellationToken)
        {
            Assert.Same(store, value);
            SaveAttempts++;
            return Task.FromResult(acceptsWrite);
        }
    }
}
