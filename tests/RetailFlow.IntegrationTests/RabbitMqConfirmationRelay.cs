using System.Net;
using System.Net.Sockets;

namespace RetailFlow.IntegrationTests;

internal sealed class RabbitMqConfirmationRelay : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task forwarding;
    private volatile bool blockBrokerReplies;

    public RabbitMqConfirmationRelay(Uri broker)
    {
        listener.Start();
        ConnectionUri = new UriBuilder(broker) { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port }.Uri;
        forwarding = ForwardAsync(broker, lifetime.Token);
    }

    public Uri ConnectionUri { get; }

    public void BlockBrokerReplies() => blockBrokerReplies = true;

    public async Task DisconnectAsync()
    {
        await lifetime.CancelAsync();
        await forwarding;
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        listener.Dispose();
        lifetime.Dispose();
    }

    private async Task ForwardAsync(Uri broker, CancellationToken cancellationToken)
    {
        try
        {
            using var publisher = await listener.AcceptTcpClientAsync(cancellationToken);
            using var upstream = new TcpClient();
            await upstream.ConnectAsync(broker.Host, broker.Port, cancellationToken);
            using var fromPublisher = publisher.GetStream();
            using var fromBroker = upstream.GetStream();
            var send = fromPublisher.CopyToAsync(fromBroker, cancellationToken);
            var receive = ForwardBrokerRepliesAsync(fromBroker, fromPublisher, cancellationToken);
            await Task.WhenAny(send, receive);
            await lifetime.CancelAsync();
            await Task.WhenAll(send, receive);
        }
        catch (Exception error) when (cancellationToken.IsCancellationRequested && error is OperationCanceledException or IOException or SocketException)
        {
        }
    }

    private async Task ForwardBrokerRepliesAsync(Stream broker, Stream publisher, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        while (true)
        {
            var read = await broker.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                return;
            }

            if (blockBrokerReplies)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            await publisher.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }
}
