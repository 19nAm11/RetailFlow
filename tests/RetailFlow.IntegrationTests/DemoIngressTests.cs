using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using RetailFlow.Api.Http;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed class DemoIngressTests
{
    [Theory]
    [InlineData("10.85.0.4/32", "10.85.0.4", "https", 200)]
    [InlineData("10.85.0.4/32", "::ffff:10.85.0.4", "https", 200)]
    [InlineData("10.85.0.4/32", "10.85.0.5", "https", 400)]
    [InlineData("10.85.0.4/32", "127.0.0.1", "https", 400)]
    [InlineData("10.85.0.4/32", "10.85.0.4", "http, https", 400)]
    [InlineData("10.85.0.4/32", "10.85.0.4", "http", 400)]
    [InlineData("", "10.85.0.4", "https", 400)]
    public async Task OnlyTrustedDemoPeersCanForwardHttps(string networks, string peer, string protocol, int expected)
    {
        await using var app = CreateApi(networks);
        app.UseRetailFlowHttp(hosted: true);
        app.MapGet("/api/v1/test", (HttpContext context) => Results.Ok(new
        {
            context.Request.Scheme,
            Peer = context.Connection.RemoteIpAddress?.ToString()
        }));
        await app.StartAsync();
        var result = await app.GetTestServer().SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
            context.Connection.LocalPort = 8080;
            context.Request.Method = "GET";
            context.Request.Path = "/api/v1/test";
            context.Request.Headers["X-Forwarded-Proto"] = protocol;
            context.Request.Headers["X-Forwarded-For"] = "192.0.2.10";
        });
        Assert.Equal(expected, result.Response.StatusCode);
        Assert.Equal(peer, result.Connection.RemoteIpAddress?.ToString());
        Assert.Equal(expected == 200 ? "https" : "http", result.Request.Scheme);
    }

    [Theory]
    [InlineData("0.0.0.0/0")]
    [InlineData("10.0.0.0/8")]
    [InlineData("192.0.2.1/32")]
    [InlineData("10.85.0.4/32,")]
    [InlineData("::/0")]
    public async Task RejectsUnsafeIngressTrustAtStartup(string networks)
    {
        await using var app = CreateApi(networks);
        var error = Assert.Throws<InvalidOperationException>(() => app.UseRetailFlowHttp(hosted: true));
        Assert.Contains("IngressProxyCidrs", error.Message);
    }

    private static WebApplication CreateApi(string networks)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Configuration["Deployment:Profile"] = "demo";
        builder.Configuration["Deployment:IngressProxyCidrs"] = networks;
        builder.AddRetailFlowHttp(hosted: true);
        return builder.Build();
    }
}
