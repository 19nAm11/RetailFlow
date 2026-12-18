using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using RetailFlow.Domain.Catalog;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class ProductApiTests
{
    [Fact]
    public Task ListSearchMatchesNameOrSkuAndComposesWithActiveStatus() => RunAsync(async (db, api, ct) =>
    {
        Assert.Empty((await ReadPageAsync(api, Products, ct)).Items);
        db.Products.AddRange(ListProduct("A-01", "Édition Mug"), ListProduct("MUG-02", "Thermos", active: false),
            ListProduct("C-03", "Édition Bottle"));
        await db.SaveChangesAsync(ct);

        var both = await ReadPageAsync(api, $"{Products}?search=%20mUg%20", ct);
        Assert.Equal(new[] { "A-01", "MUG-02" }, Skus(both));
        Assert.Null(both.NextCursor);
        Assert.Equal("A-01", Assert.Single(Skus(await ReadPageAsync(api, $"{Products}?search=mug&isActive=true", ct))));
        Assert.Equal("MUG-02", Assert.Single(Skus(await ReadPageAsync(api, $"{Products}?search=mug&isActive=false", ct))));
        Assert.Equal(new[] { "A-01", "C-03" }, Skus(await ReadPageAsync(api, $"{Products}?search=%C3%A9DITION", ct)));

        var noMatch = await ReadPageAsync(api, $"{Products}?search=absent", ct);
        Assert.Empty(noMatch.Items);
        Assert.Null(noMatch.NextCursor);
        Assert.Equal(new[] { "currency", "id", "isActive", "name", "sku", "unitPrice" },
            both.Items[0].EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
    });

    [Fact]
    public Task SpecialCharactersAreLiteralAndSqlUsesParametersAndAProjection()
    {
        var sql = new ProductListSql();
        return RunAsync(async (db, api, ct) =>
        {
            db.Products.AddRange(ListProduct("A-01", "O'Reilly 100%_Sale\\Kit"), ListProduct("B-02", "OReilly 100XSellKit"));
            await db.SaveChangesAsync(ct);

            foreach (var term in new[] { "%", "_", "\\", "o'reilly", "100%_sale\\kit" })
            {
                var page = await ReadPageAsync(api, $"{Products}?search={Uri.EscapeDataString(term)}&limit=1", ct);
                Assert.Equal("A-01", Assert.Single(Skus(page)));
                Assert.Null(page.NextCursor);
            }

            var query = sql.Commands.Last();
            Assert.Contains("ILIKE", query.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("100%_sale", query.Text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("%100\\%\\_sale\\\\kit%", query.Parameters);
            Assert.Contains(2, query.Parameters);
            Assert.DoesNotContain("description", query.Text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("created_at", query.Text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("updated_at", query.Text, StringComparison.OrdinalIgnoreCase);
        }, sql);
    }

    [Fact]
    public Task ListEnforcesPageSizeAndUsesStableKeysetOrderForTies() => RunAsync(async (db, api, ct) =>
    {
        var products = Enumerable.Range(1, 102).Select(number => ListProduct($"RF-{103 - number:D3}", "Same name",
            id: new Guid(number, 0, 0, new byte[8]))).ToArray();
        db.Products.AddRange(products.Reverse());
        await db.SaveChangesAsync(ct);

        var defaultPage = await ReadPageAsync(api, Products, ct);
        Assert.Equal(products.Reverse().Take(25).Select(product => product.Sku), Skus(defaultPage));
        Assert.NotNull(defaultPage.NextCursor);

        var maxPagePath = $"{Products}?sort=-sku&limit=100";
        var maxPage = await ReadPageAsync(api, maxPagePath, ct);
        Assert.Equal(products.Take(100).Select(product => product.Sku), Skus(maxPage));
        var last = await ReadPageAsync(api, NextPage(maxPagePath, maxPage.NextCursor), ct);
        Assert.Equal(products.Skip(100).Select(product => product.Sku), Skus(last));
        Assert.Null(last.NextCursor);

        foreach (var (sort, first, second) in new[] { ("name", products[0], products[1]), ("-name", products[^1], products[^2]) })
        {
            var path = $"{Products}?sort={sort}&limit=1";
            var page = await ReadPageAsync(api, path, ct);
            Assert.Equal(first.Id, Assert.Single(page.Items).GetProperty("id").GetGuid());
            var next = await ReadPageAsync(api, NextPage(path, page.NextCursor), ct);
            Assert.Equal(second.Id, Assert.Single(next.Items).GetProperty("id").GetGuid());
        }

        var longName = new string('é', Product.MaxNameLength);
        db.Products.AddRange(ListProduct("LONG-1", longName), ListProduct("LONG-2", longName));
        await db.SaveChangesAsync(ct);
        var longPath = $"{Products}?search={Uri.EscapeDataString(longName)}&sort=name&limit=1";
        var longFirst = await ReadPageAsync(api, longPath, ct);
        var longLast = await ReadPageAsync(api, NextPage(longPath, longFirst.NextCursor), ct);
        Assert.NotEqual(Assert.Single(Skus(longFirst)), Assert.Single(Skus(longLast)));
        Assert.Null(longLast.NextCursor);
    });

    [Fact]
    public Task ListRejectsInvalidSortAndFilterAndPageParameters() => RunAsync(async (_, api, ct) =>
    {
        var token = api.Token("admin");
        foreach (var (query, field) in new[]
                 {
                     ("sort=unitPrice", "sort"), ("sort=name,sku", "sort"), ("sort=", "sort"),
                     ("limit=0", "limit"), ("limit=101", "limit"), ("limit=-1", "limit"), ("limit=99999999999999", "limit"),
                     ("limit=two", "limit"), ("isActive=1", "isActive"), ("isActive=", "isActive"), ("search=%20", "search"),
                     ("search=mug%00kit", "search"), ($"search={new string('x', Product.MaxNameLength + 1)}", "search"),
                     ("offset=1", "query")
                 })
        {
            using var response = await api.SendAsync(HttpMethod.Get, $"{Products}?{query}", null, token, ct);
            using var problem = await AssertProblemAsync(response, HttpStatusCode.BadRequest, "validation-failed", ct);
            Assert.Single(problem.RootElement.GetProperty("errors").GetProperty(field).EnumerateArray());
        }

        using var duplicate = await api.SendAsync(HttpMethod.Get, $"{Products}?sort=sku&sort=name", null, token, ct);
        using var duplicateProblem = await AssertProblemAsync(duplicate, HttpStatusCode.BadRequest, "validation-failed", ct);
    });

    [Fact]
    public Task ListRequiresAdminAndRejectsCursorsFromAnotherQueryOrActor() => RunAsync(async (db, api, ct) =>
    {
        db.Products.AddRange(ListProduct("A", "Bottle"), ListProduct("B", "Beaker"));
        db.UserAccounts.AddRange(Account("viewer"), Account("other-admin", isAdmin: true));
        await db.SaveChangesAsync(ct);

        using var anonymous = await api.SendAsync(HttpMethod.Get, Products, null, null, ct);
        using var anonymousProblem = await AssertProblemAsync(anonymous, HttpStatusCode.Unauthorized, "authentication-required", ct);
        using var forbidden = await api.SendAsync(HttpMethod.Get, Products, null, api.Token("viewer"), ct);
        using var forbiddenProblem = await AssertProblemAsync(forbidden, HttpStatusCode.Forbidden, "forbidden", ct);

        var path = $"{Products}?search=b&isActive=true&sort=sku&limit=1";
        var page = await ReadPageAsync(api, path, ct);
        Assert.NotNull(page.NextCursor);
        var token = api.Token("admin");
        foreach (var changed in new[] { path.Replace("search=b", "search=a", StringComparison.Ordinal),
                     path.Replace("true", "false", StringComparison.Ordinal), path.Replace("sort=sku", "sort=name", StringComparison.Ordinal),
                     path.Replace("limit=1", "limit=2", StringComparison.Ordinal) })
        {
            using var response = await api.SendAsync(HttpMethod.Get, NextPage(changed, page.NextCursor), null, token, ct);
            using var problem = await AssertProblemAsync(response, HttpStatusCode.BadRequest, "invalid-cursor", ct);
        }

        using var tampered = await api.SendAsync(HttpMethod.Get, NextPage(path, "invalid"), null, token, ct);
        using var tamperedProblem = await AssertProblemAsync(tampered, HttpStatusCode.BadRequest, "invalid-cursor", ct);
        using var wrongActor = await api.SendAsync(HttpMethod.Get, NextPage(path, page.NextCursor), null, api.Token("other-admin"), ct);
        using var actorProblem = await AssertProblemAsync(wrongActor, HttpStatusCode.BadRequest, "invalid-cursor", ct);
    });

    private static Product ListProduct(string sku, string name, bool active = true, Guid? id = null)
    {
        var timestamp = DateTime.UtcNow;
        var product = new Product(id ?? Guid.NewGuid(), sku, name, "Detail only", 1.99m, timestamp);
        product.SetActive(active, timestamp);
        return product;
    }

    private static async Task<(JsonElement[] Items, string? NextCursor)> ReadPageAsync(ProductApi api, string path, CancellationToken ct)
    {
        using var response = await api.SendAsync(HttpMethod.Get, path, null, api.Token("admin"), ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return (body.RootElement.GetProperty("items").EnumerateArray().Select(item => item.Clone()).ToArray(),
            body.RootElement.GetProperty("nextCursor").GetString());
    }

    private static IEnumerable<string?> Skus((JsonElement[] Items, string? NextCursor) page) =>
        page.Items.Select(item => item.GetProperty("sku").GetString());

    private static string NextPage(string path, string? cursor)
    {
        Assert.NotNull(cursor);
        return $"{path}&cursor={Uri.EscapeDataString(cursor)}";
    }

    private sealed class ProductListSql : DbCommandInterceptor
    {
        public ConcurrentQueue<(string Text, object?[] Parameters)> Commands { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM retailflow.products", StringComparison.Ordinal))
            {
                Commands.Enqueue((command.CommandText, command.Parameters.Cast<DbParameter>().Select(parameter => parameter.Value).ToArray()));
            }

            return ValueTask.FromResult(result);
        }
    }
}
