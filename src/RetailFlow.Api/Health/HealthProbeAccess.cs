using System.Net;
using Microsoft.Extensions.Options;

namespace RetailFlow.Api.Health;

internal sealed class ReadinessOptions
{
    public string[] AllowedNetworks { get; set; } = [];
}

internal sealed class HealthProbeAccess(IOptions<ReadinessOptions> options, IHostEnvironment environment)
{
    private readonly IPNetwork[] allowedNetworks = options.Value.AllowedNetworks.Select(IPNetwork.Parse).ToArray();

    public bool CanCheckReadiness(IPAddress? peer)
    {
        if (peer is null)
        {
            return false;
        }

        var address = Normalize(peer);
        return environment.IsDevelopment()
            ? IPAddress.IsLoopback(address)
            : allowedNetworks.Any(network => network.Contains(address));
    }

    public static bool IsLocal(IPAddress? peer) => peer is not null && IPAddress.IsLoopback(Normalize(peer));

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
