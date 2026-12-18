using RetailFlow.Domain.Stores;
using Xunit;

namespace RetailFlow.UnitTests;

public sealed class StoreTests
{
    private static readonly DateTime CreatedAt = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void NewStoreNormalizesItsDetailsAndStartsActive()
    {
        var id = Guid.NewGuid();
        var store = new Store(id, "  fl_tampa-01  ", " Tampa North ", " Tampa ", " FL ", " us ", CreatedAt);

        Assert.Equal(id, store.Id);
        Assert.Equal("FL_TAMPA-01", store.Code);
        Assert.Equal("Tampa North", store.Name);
        Assert.Equal("Tampa", store.City);
        Assert.Equal("FL", store.Region);
        Assert.Equal("US", store.CountryCode);
        Assert.True(store.IsActive);
        Assert.Equal(CreatedAt, store.CreatedAtUtc);
        Assert.Equal(CreatedAt, store.UpdatedAtUtc);
        Assert.Equal(DateTimeKind.Utc, store.UpdatedAtUtc.Kind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-NORTH")]
    [InlineData("NORTH 01")]
    [InlineData("FL/01")]
    [InlineData("CAFÉ")]
    [InlineData("NORTH-\u017F")]
    public void InvalidCodesAreRejected(string code)
    {
        Assert.Equal("code", Assert.ThrowsAny<ArgumentException>(() => CreateStore(code: code)).ParamName);
    }

    [Fact]
    public void EmptyIdAndOversizedCodeAreRejected()
    {
        Assert.Equal("id", Assert.Throws<ArgumentException>(() =>
            new Store(Guid.Empty, "NORTH", "North", "Tampa", null, "US", CreatedAt)).ParamName);
        Assert.Equal("code", Assert.Throws<ArgumentException>(() =>
            CreateStore(code: new string('A', Store.MaxCodeLength + 1))).ParamName);
    }

    [Fact]
    public void StoreTextFieldsEnforceTheirLengthLimits()
    {
        var code = new string('N', Store.MaxCodeLength);
        var name = new string('N', Store.MaxNameLength);
        var location = new string('T', Store.MaxLocationFieldLength);
        var store = new Store(Guid.NewGuid(), code, name, location, location, "US", CreatedAt);

        Assert.Equal(code, store.Code);
        Assert.Equal(name, store.Name);
        Assert.Equal(location, store.City);
        Assert.Equal(location, store.Region);
        Assert.Equal("name", Assert.Throws<ArgumentException>(() =>
            store.UpdateDetails(name + "X", location, location, "US", CreatedAt)).ParamName);
        Assert.Equal("city", Assert.Throws<ArgumentException>(() =>
            store.UpdateDetails(name, location + "X", location, "US", CreatedAt)).ParamName);
        Assert.Equal("region", Assert.Throws<ArgumentException>(() =>
            store.UpdateDetails(name, location, location + "X", "US", CreatedAt)).ParamName);
    }

    [Theory]
    [InlineData("name", " ", "Tampa", "FL", "US")]
    [InlineData("name", "North\nStore", "Tampa", "FL", "US")]
    [InlineData("city", "North", " ", "FL", "US")]
    [InlineData("countryCode", "North", "Tampa", "FL", "USA")]
    [InlineData("countryCode", "North", "Tampa", "FL", "U1")]
    [InlineData("countryCode", "North", "Tampa", "FL", "U\u017F")]
    public void InvalidDetailsAreRejectedWithoutChangingExistingState(
        string parameter, string name, string city, string region, string countryCode)
    {
        var store = CreateStore();

        var error = Assert.ThrowsAny<ArgumentException>(() =>
            store.UpdateDetails(name, city, region, countryCode, CreatedAt.AddMinutes(5)));

        Assert.Equal(parameter, error.ParamName);
        Assert.Equal("North", store.Name);
        Assert.Equal("Tampa", store.City);
        Assert.Null(store.Region);
        Assert.Equal("US", store.CountryCode);
        Assert.Equal(CreatedAt, store.UpdatedAtUtc);
    }

    [Fact]
    public void UpdatesPreserveIdentityAndAdvanceAuditTimeOnlyOnChanges()
    {
        var store = CreateStore();
        var id = store.Id;
        var changedAt = CreatedAt.AddMinutes(1);
        var deactivatedAt = changedAt.AddMinutes(1);
        var reactivatedAt = deactivatedAt.AddMinutes(1);

        store.UpdateDetails(" North Annex ", " Orlando ", " ", " us ", changedAt);
        store.UpdateDetails("North Annex", "Orlando", null, "US", changedAt.AddSeconds(1));

        Assert.Equal("North Annex", store.Name);
        Assert.Equal("Orlando", store.City);
        Assert.Null(store.Region);
        Assert.Equal(changedAt, store.UpdatedAtUtc);

        store.SetActive(false, deactivatedAt);
        store.SetActive(false, deactivatedAt.AddSeconds(1));
        Assert.False(store.IsActive);
        Assert.Equal(deactivatedAt, store.UpdatedAtUtc);

        store.SetActive(true, reactivatedAt);
        Assert.True(store.IsActive);
        Assert.Equal(reactivatedAt, store.UpdatedAtUtc);
        Assert.Equal(id, store.Id);
        Assert.Equal("NORTH", store.Code);
        Assert.Equal(CreatedAt, store.CreatedAtUtc);
    }

    [Fact]
    public void NonUtcAndBackdatedTimestampsAreRejected()
    {
        var store = CreateStore();
        var unspecified = DateTime.SpecifyKind(CreatedAt, DateTimeKind.Unspecified);
        var changedAt = CreatedAt.AddHours(1);

        Assert.Equal("createdAtUtc", Assert.Throws<ArgumentException>(() => CreateStore(utc: unspecified)).ParamName);
        Assert.Equal("updatedAtUtc", Assert.Throws<ArgumentException>(() => store.SetActive(false, unspecified)).ParamName);
        store.SetActive(false, changedAt);
        Assert.Equal("updatedAtUtc", Assert.Throws<ArgumentException>(() =>
            store.UpdateDetails("East", "Tampa", null, "US", CreatedAt)).ParamName);
        Assert.Equal(changedAt, store.UpdatedAtUtc);
        Assert.Equal("North", store.Name);
    }

    [Fact]
    public void CombinedUpdateValidatesDetailsBeforeChangingStatusAndRepeatsAreNoOps()
    {
        var store = CreateStore();
        var changedAt = CreatedAt.AddMinutes(1);
        Assert.Throws<ArgumentException>(() => store.Update("North Annex", " ", null, "US", false, changedAt));
        Assert.True(store.IsActive);
        Assert.Equal("North", store.Name);
        Assert.Equal(CreatedAt, store.UpdatedAtUtc);

        Assert.True(store.Update(" North Annex ", " Tampa ", " FL ", " us ", false, changedAt));
        Assert.False(store.IsActive);
        Assert.Equal("North Annex", store.Name);
        Assert.Equal("FL", store.Region);
        Assert.False(store.Update("North Annex", "Tampa", "FL", "US", false, changedAt.AddSeconds(1)));
        Assert.Equal(changedAt, store.UpdatedAtUtc);
        Assert.True(store.Update(store.Name, store.City, null, store.CountryCode, true, changedAt.AddMinutes(1)));
        Assert.True(store.IsActive);
        Assert.Null(store.Region);
        Assert.Equal("NORTH", store.Code);
        Assert.Equal(CreatedAt, store.CreatedAtUtc);
    }

    private static Store CreateStore(string code = "NORTH", DateTime? utc = null) =>
        new(Guid.NewGuid(), code, "North", "Tampa", null, "US", utc ?? CreatedAt);
}
