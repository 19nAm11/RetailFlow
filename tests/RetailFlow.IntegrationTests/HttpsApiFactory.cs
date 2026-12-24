using Microsoft.AspNetCore.Mvc.Testing;

namespace RetailFlow.IntegrationTests;

// TestServer uses the request URI's scheme without opening a network socket.
internal class HttpsApiFactory : WebApplicationFactory<Program>
{
    public static readonly Uri Address = new("https://api.example.test");

    protected HttpsApiFactory()
    {
        ClientOptions.BaseAddress = Address;
    }
}
