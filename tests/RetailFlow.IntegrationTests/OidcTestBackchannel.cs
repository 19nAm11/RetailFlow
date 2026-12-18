using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;

namespace RetailFlow.IntegrationTests;

internal sealed class OidcTestBackchannel(string authority, string discoveryIssuer, string keyId, RSAParameters publicKey,
    ConcurrentQueue<string>? requests = null) : HttpMessageHandler
{
    private readonly string _issuerBase = authority.TrimEnd('/');

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var address = request.RequestUri!.AbsoluteUri;
        var keysUrl = $"{_issuerBase}/keys";
        requests?.Enqueue(address);

        JsonContent? content = null;
        if (address == $"{_issuerBase}/.well-known/openid-configuration")
        {
            content = JsonContent.Create(new { issuer = discoveryIssuer, jwks_uri = keysUrl });
        }
        else if (address == keysUrl)
        {
            content = JsonContent.Create(new
            {
                keys = new[]
                {
                    new
                    {
                        kty = "RSA", use = "sig", kid = keyId, n = Base64UrlEncoder.Encode(publicKey.Modulus),
                        e = Base64UrlEncoder.Encode(publicKey.Exponent)
                    }
                }
            });
        }

        return Task.FromResult(content is null ? new HttpResponseMessage(HttpStatusCode.NotFound) :
            new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }
}
