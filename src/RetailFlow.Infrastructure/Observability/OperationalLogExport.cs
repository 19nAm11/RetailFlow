using Microsoft.Extensions.Logging;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;

namespace RetailFlow.Infrastructure.Observability;

// This exporter only receives the console formatter's approved fields. Registering OTLP on
// the host's logger factory would also export raw framework state and exception details.
public sealed class OperationalLogExport : IDisposable
{
    private readonly ILoggerFactory factory;
    private readonly ILogger logger;

    internal OperationalLogExport(LogIdentity host, Uri endpoint)
    {
        factory = LoggerFactory.Create(logging => logging
            .SetMinimumLevel(LogLevel.Trace)
            .AddOpenTelemetry(options =>
            {
                options.SetResourceBuilder(TelemetryExport.Resource(host));
                options.IncludeScopes = false;
                options.IncludeFormattedMessage = true;
                options.AddOtlpExporter(export =>
                {
                    export.Protocol = OtlpExportProtocol.HttpProtobuf;
                    export.Endpoint = endpoint;
                });
            }));
        logger = factory.CreateLogger("RetailFlow.Operations");
    }

    internal void Emit(LogLevel level, int code, string name, Dictionary<string, object?> fields)
    {
        // Copy scalar fields into OTLP attributes, keeping GUIDs searchable as strings.
        var attributes = new List<KeyValuePair<string, object?>>(fields.Count);
        foreach (var (key, value) in fields)
        {
            if (value is DateTimeOffset)
            {
                continue; // The SDK timestamps the record itself.
            }
            attributes.Add(new(key, value is Guid id ? id.ToString("D") : value));
        }

        logger.Log(level, new EventId(code, name), attributes, null, (_, _) => name);
    }

    public void Dispose() => factory.Dispose();
}
