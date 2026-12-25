using Microsoft.Extensions.Configuration;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;

namespace RetailFlow.Infrastructure.Observability;

public static class TelemetryExport
{
    internal static ResourceBuilder Resource(LogIdentity identity) =>
        ResourceBuilder.CreateEmpty().AddService(identity.ServiceName, autoGenerateServiceInstanceId: false)
            .AddAttributes([new("deployment.environment.name", identity.EnvironmentName)]);

    internal static Uri? Endpoint(IConfiguration configuration, string key)
    {
        var setting = configuration[key];
        if (string.IsNullOrWhiteSpace(setting))
        {
            return null;
        }
        if (!Uri.TryCreate(setting, UriKind.Absolute, out var endpoint) ||
            !(endpoint.Scheme == "https" || (endpoint.IsLoopback && endpoint.Scheme == "http")) ||
            endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
        {
            throw new InvalidOperationException("Invalid telemetry collector endpoint.");
        }
        return endpoint;
    }

    public static MeterProvider? StartMetrics(IConfiguration configuration, LogService service, string environment, string meter)
    {
        var endpoint = Endpoint(configuration, "OTEL_EXPORTER_OTLP_METRICS_ENDPOINT");
        if (endpoint is null)
        {
            return null;
        }

        return Sdk.CreateMeterProviderBuilder()
            .SetResourceBuilder(Resource(new LogIdentity(service, environment)))
            .AddMeter(meter)
            .AddView("retailflow.http.request.duration", new ExplicitBucketHistogramConfiguration
            {
                Boundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10, 30]
            })
            .AddView("retailflow.job.duration", new ExplicitBucketHistogramConfiguration
            {
                Boundaries = [0.01, 0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10, 30, 60, 120]
            })
            .AddOtlpExporter(options =>
            {
                options.Protocol = OtlpExportProtocol.HttpProtobuf;
                options.Endpoint = endpoint;
            })
            .Build();
    }
}
