using System.Globalization;
using System.Text.Json;
using Xunit;

namespace RetailFlow.IntegrationTests;

// Wire expectations are deliberately independent of the API's CLR records and serialization settings.
internal static class WireDto
{
    private static void Text(JsonElement value) => Assert.False(string.IsNullOrWhiteSpace(value.GetString()));
    private static void Id(JsonElement value) => Assert.NotEqual(Guid.Empty, value.GetGuid());
    private static void Boolean(JsonElement value) => _ = value.GetBoolean();
    private static void Integer(JsonElement value) => _ = value.GetInt64();
    private static void Money(JsonElement value) => Assert.Equal(decimal.Round(value.GetDecimal(), 2), value.GetDecimal());
    private static void Currency(JsonElement value) => Assert.Equal("USD", value.GetString());
    private static void Utc(JsonElement value) => Assert.Equal(DateTimeKind.Utc, value.GetDateTime().Kind);
    private static void Date(JsonElement value) => Assert.True(DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd",
        CultureInfo.InvariantCulture, DateTimeStyles.None, out _));

    private static Action<JsonElement> Nullable(Action<JsonElement> check) => value =>
    {
        if (value.ValueKind != JsonValueKind.Null)
        {
            check(value);
        }
    };

    public static Action<JsonElement> Rows(Action<JsonElement> check) => value =>
    {
        Assert.NotEmpty(value.EnumerateArray());
        Assert.All(value.EnumerateArray(), check);
    };

    private static Action<JsonElement> Fields(params (string Name, Action<JsonElement> Check)[] fields) => value =>
    {
        Assert.Equal(fields.Select(f => f.Name).Order(), value.EnumerateObject().Select(p => p.Name).Order());
        foreach (var (name, check) in fields)
        {
            check(value.GetProperty(name));
        }
    };

    public static Action<JsonElement> Page(Action<JsonElement> item) =>
        Fields(("items", Rows(item)), ("nextCursor", Nullable(Text)));

    public static readonly Action<JsonElement> Profile = Fields(("id", Id), ("createdAt", Utc), ("isAdmin", Boolean),
        ("globalStorePermissions", Rows(Text)), ("memberships", Rows(Fields(("userId", Id), ("storeId", Id),
            ("role", Text), ("grantedAt", Utc), ("permissions", Rows(Text))))));

    public static readonly Action<JsonElement> Grant = Fields(("userId", Id), ("storeId", Id), ("role", Text), ("grantedAt", Utc));
    public static readonly Action<JsonElement> UserSummary = Fields(("id", Id), ("createdAt", Utc),
        ("disabledAt", Nullable(Utc)), ("isAdmin", Boolean));
    public static readonly Action<JsonElement> User = Fields(("id", Id), ("createdAt", Utc), ("disabledAt", Nullable(Utc)),
        ("isAdmin", Boolean), ("identityIssuer", Text), ("identitySubject", Text),
        ("memberships", value => Assert.All(value.EnumerateArray(), Grant)));

    public static readonly Action<JsonElement> Store = Fields(("id", Id), ("code", Text), ("name", Text), ("city", Text),
        ("region", Nullable(Text)), ("countryCode", Text), ("isActive", Boolean), ("createdAt", Utc), ("updatedAt", Utc));
    public static readonly Action<JsonElement> Product = Fields(("id", Id), ("sku", Text), ("name", Text),
        ("description", Nullable(Text)), ("unitPrice", Money), ("currency", Currency), ("isActive", Boolean),
        ("createdAt", Utc), ("updatedAt", Utc));
    public static readonly Action<JsonElement> ProductSummary = Fields(("id", Id), ("sku", Text), ("name", Text),
        ("unitPrice", Money), ("currency", Currency), ("isActive", Boolean));
    public static readonly Action<JsonElement> StoreProduct = Fields(("id", Id), ("sku", Text), ("name", Text));

    public static readonly Action<JsonElement> Stock = Fields(("storeId", Id), ("productId", Id), ("sku", Text),
        ("onHand", Integer), ("reserved", Integer), ("available", Integer), ("updatedAt", Nullable(Utc)),
        ("reorderThreshold", Nullable(Integer)), ("isLowStock", Boolean));
    public static readonly Action<JsonElement> StockRow = Fields(("storeId", Id), ("productId", Id), ("sku", Text),
        ("name", Text), ("unitPrice", Money), ("currency", Currency), ("isActive", Boolean), ("onHand", Integer),
        ("reserved", Integer), ("available", Integer), ("updatedAt", Utc), ("reorderThreshold", Integer), ("isLowStock", Boolean));
    public static readonly Action<JsonElement> Replenishment = Fields(("storeId", Id), ("productId", Id), ("sku", Text),
        ("name", Text), ("isActive", Boolean), ("onHand", Integer), ("reserved", Integer), ("available", Integer),
        ("reorderThreshold", Integer), ("availableShortfall", Integer), ("physicalShortfall", Integer),
        ("reservationShortfall", Integer), ("suggestedReplenishment", Integer));

    private static readonly Action<JsonElement> Balance = Fields(("onHand", Integer), ("reserved", Integer), ("available", Integer));
    public static readonly Action<JsonElement> UserMovement = Fields(("id", Id), ("storeId", Id), ("productId", Id),
        ("sku", Text), ("orderId", Nullable(Id)), ("kind", Text), ("actor", Fields(("kind", Text), ("userId", Id))),
        ("occurredAt", Utc), ("correlationId", Id), ("reason", Nullable(Text)), ("reasonCode", Nullable(Text)),
        ("onHandDelta", Integer), ("reservedDelta", Integer), ("before", Balance), ("after", Balance));

    public static readonly Action<JsonElement> Order = Fields(("id", Id), ("storeId", Id), ("status", Text),
        ("totalAmount", Money), ("currency", Currency), ("createdAt", Utc), ("expiresAt", Utc), ("closedAt", Nullable(Utc)),
        ("items", Rows(Fields(("productId", Id), ("sku", Text), ("quantity", Integer), ("unitPrice", Money), ("lineTotal", Money)))));
    public static readonly Action<JsonElement> OrderSummary = Fields(("id", Id), ("storeId", Id), ("status", Text),
        ("totalAmount", Money), ("currency", Currency), ("createdAt", Utc), ("expiresAt", Utc), ("closedAt", Nullable(Utc)));
    public static readonly Action<JsonElement> Events = Fields(("orderId", Id), ("events", Rows(Fields(("sequence", Integer),
        ("eventType", Text), ("occurredAt", Utc), ("actor", Fields(("kind", Text), ("userId", Nullable(Id)),
            ("processName", Nullable(Text)))), ("correlationId", Nullable(Id))))));

    public static readonly Action<JsonElement> StoreSummary = Fields(("storeId", Id), ("pending", Integer),
        ("confirmed", Integer), ("cancelled", Integer), ("expired", Integer));
    public static readonly Action<JsonElement> Sales = Fields(("completedOrders", Integer), ("completedSalesUsd", Money));
    public static readonly Action<JsonElement> DailySales = Fields(("date", Date), ("completedOrders", Integer),
        ("completedSalesUsd", Money));
    public static readonly Action<JsonElement> DailyOrders = Fields(("date", Date), ("reserved", Integer),
        ("confirmed", Integer), ("cancelled", Integer), ("expired", Integer));
    public static readonly Action<JsonElement> TopProduct = Fields(("productId", Id), ("sku", Text), ("name", Text),
        ("unitsSold", Integer), ("completedSalesUsd", Money));
    public static readonly Action<JsonElement> Operations = Fields(("activeReservations", Integer), ("hasMoreLowStock", Boolean),
        ("lowStock", Rows(Fields(("storeId", Id), ("productId", Id), ("sku", Text), ("name", Text), ("onHand", Integer),
            ("reserved", Integer), ("available", Integer), ("reorderThreshold", Integer)))));
}
