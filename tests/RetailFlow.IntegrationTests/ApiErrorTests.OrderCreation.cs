using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using RetailFlow.Api.Orders;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class ApiErrorTests
{
    private const string OrderContractTestRoute = "/api/v1/test-order-creation-contract";
    private const string StoreId = "f7d83b4d-c7f9-4b29-846a-1e0a0d0316c3";
    private const string ProductId = "e04dcdf4-574a-4ccc-9a57-93da3dbcbed5";
    private const string EmptyId = "00000000-0000-0000-0000-000000000000";
    private const string ValidKey = "Cart-1A._";
    private const string ValidItem = "{\"productId\":\"" + ProductId + "\",\"quantity\":1}";
    private const string ValidOrder = "{\"storeId\":\"" + StoreId + "\",\"items\":[" + ValidItem + "]}";

    [Theory]
    [InlineData(1, 1, HttpStatusCode.NoContent)]
    [InlineData(2, 10, HttpStatusCode.NoContent)]
    [InlineData(50, int.MaxValue, HttpStatusCode.NoContent)]
    [InlineData(0, 1, HttpStatusCode.BadRequest)]
    [InlineData(51, 1, HttpStatusCode.BadRequest)]
    public async Task OrderCreationAppliesItemCountAndIntegerBoundaries(int count, int quantity, HttpStatusCode expected)
    {
        var json = JsonSerializer.Serialize(new
        {
            storeId = StoreId,
            items = Enumerable.Range(0, count).Select(_ => new { productId = Guid.NewGuid(), quantity })
        });
        await using var app = await StartTestApiAsync();
        using var client = app.GetTestClient();
        using var response = await SendOrderContractAsync(client, json, [ValidKey]);
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.BadRequest)
        {
            using var problem = await AssertProblemAsync(response, expected, "validation-failed");
            Assert.True(problem.RootElement.GetProperty("errors").TryGetProperty("items", out _));
        }
    }

    [Theory]
    [InlineData(EmptyId, ValidItem, "storeId")]
    [InlineData(StoreId, "{\"productId\":\"" + EmptyId + "\",\"quantity\":1}", "items[0].productId")]
    [InlineData(StoreId, "{\"productId\":\"" + ProductId + "\",\"quantity\":0}", "items[0].quantity")]
    [InlineData(StoreId, "{\"productId\":\"" + ProductId + "\",\"quantity\":-1}", "items[0].quantity")]
    [InlineData(StoreId, "null", "items[0]")]
    [InlineData(StoreId, ValidItem + ",{\"productId\":\"" + ProductId + "\",\"quantity\":2}", "items[1].productId")]
    public async Task OrderCreationReportsInvalidFields(string storeId, string items, string field)
    {
        var json = $$"""{"storeId":"{{storeId}}","items":[{{items}}]}""";
        await using var app = await StartTestApiAsync();
        using var client = app.GetTestClient();
        using var response = await SendOrderContractAsync(client, json, [ValidKey]);
        using var problem = await AssertProblemAsync(response, HttpStatusCode.BadRequest, "validation-failed");
        Assert.False(string.IsNullOrWhiteSpace(problem.RootElement.GetProperty("errors").GetProperty(field)[0].GetString()));
    }

    [Theory]
    [InlineData(ValidOrder, "\"status\":\"confirmed\"")]
    [InlineData(ValidOrder, "\"totalAmount\":0")]
    [InlineData(ValidOrder, "\"currency\":\"USD\"")]
    [InlineData(ValidItem, "\"unitPrice\":0")]
    [InlineData(ValidItem, "\"lineTotal\":0")]
    [InlineData(ValidItem, "\"storeId\":\"" + StoreId + "\"")]
    public async Task OrderCreationRejectsServerOwnedOrUnexpectedFields(string original, string field)
    {
        var modified = original[..^1] + "," + field + "}";
        var json = original == ValidOrder ? modified : ValidOrder.Replace(ValidItem, modified, StringComparison.Ordinal);
        await using var app = await StartTestApiAsync();
        using var client = app.GetTestClient();
        using var response = await SendOrderContractAsync(client, json, [ValidKey]);
        using var problem = await AssertProblemAsync(response, HttpStatusCode.BadRequest, "validation-failed");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"storeId\":\"" + StoreId + "\"}")]
    [InlineData("{\"items\":[" + ValidItem + "]}")]
    [InlineData("{\"storeId\":\"bad-id\",\"items\":[" + ValidItem + "]}")]
    [InlineData("{\"storeId\":\"" + StoreId + "\",\"items\":null}")]
    [InlineData(ValidOrder, "{\"quantity\":1}")]
    [InlineData(ValidOrder, "{\"productId\":\"" + ProductId + "\"}")]
    [InlineData(ValidOrder, "{\"productId\":\"bad-id\",\"quantity\":1}")]
    [InlineData(ValidOrder, "{\"productId\":\"" + ProductId + "\",\"quantity\":\"1\"}")]
    [InlineData(ValidOrder, "{\"productId\":\"" + ProductId + "\",\"quantity\":1.5}")]
    [InlineData(ValidOrder, "{\"productId\":\"" + ProductId + "\",\"quantity\":2147483648}")]
    public async Task OrderCreationRejectsMissingOrMalformedJsonFields(string json, string? line = null)
    {
        if (line is not null)
        {
            json = json.Replace(ValidItem, line, StringComparison.Ordinal);
        }

        await using var app = await StartTestApiAsync();
        using var client = app.GetTestClient();
        using var response = await SendOrderContractAsync(client, json, [ValidKey]);
        using var problem = await AssertProblemAsync(response, HttpStatusCode.BadRequest, "validation-failed");
    }

    public static TheoryData<string[], HttpStatusCode> OrderCreationKeys => new()
    {
        { [], HttpStatusCode.BadRequest },
        { [""], HttpStatusCode.BadRequest },
        { ["duplicate", "duplicate"], HttpStatusCode.BadRequest },
        { ["cart 123"], HttpStatusCode.BadRequest },
        { ["key,another"], HttpStatusCode.BadRequest },
        { ["café"], HttpStatusCode.BadRequest },
        { ["cart/123"], HttpStatusCode.BadRequest },
        { [new string('A', 129)], HttpStatusCode.BadRequest },
        { [new string('A', 128)], HttpStatusCode.NoContent },
        { ["A"], HttpStatusCode.NoContent },
        { [ValidKey], HttpStatusCode.NoContent }
    };

    [Theory]
    [MemberData(nameof(OrderCreationKeys))]
    public async Task OrderCreationRequiresOneWellFormedIdempotencyKey(string[] keys, HttpStatusCode expected)
    {
        await using var app = await StartTestApiAsync();
        using var client = app.GetTestClient();
        using var response = await SendOrderContractAsync(client, ValidOrder, keys);
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.BadRequest)
        {
            using var problem = await AssertProblemAsync(response, expected, "invalid-idempotency-key");
            Assert.True(problem.RootElement.GetProperty("errors").TryGetProperty("idempotencyKey", out _));
        }
    }

    private static async Task<HttpResponseMessage> SendOrderContractAsync(HttpClient client, string json, string[] keys)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, OrderContractTestRoute)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        if (keys.Length > 0)
        {
            Assert.True(request.Headers.TryAddWithoutValidation(CreateOrderRequest.IdempotencyHeader, keys));
        }

        return await client.SendAsync(request);
    }
}
