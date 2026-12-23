using System.Net;
using System.Net.Sockets;
using Npgsql;

namespace RetailFlow.IntegrationTests;

// Route only the API under test through this loopback socket. The assertion connection stays independent.
internal sealed class PostgresFaultRelay : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task accepting;
    private readonly HashSet<TcpClient> clients = [];
    private bool offline;

    public string ConnectionString { get; }

    public PostgresFaultRelay(PostgreSqlTestDatabase database, string target)
    {
        database.RequireOwnedContainer();
        var upstream = new NpgsqlConnectionStringBuilder(target);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        ConnectionString = new NpgsqlConnectionStringBuilder(target)
        {
            Host = endpoint.Address.ToString(),
            Port = endpoint.Port,
            Pooling = false,
            Timeout = 3
        }.ConnectionString;
        accepting = AcceptAsync(upstream.Host!, upstream.Port, lifetime.Token);
    }

    public void Disconnect()
    {
        lock (clients)
        {
            if (clients.Count == 0)
            {
                throw new InvalidOperationException("The fault must interrupt an active connection.");
            }

            offline = true;
            foreach (var client in clients)
            {
                client.Dispose();
            }
        }
    }

    public void Restore()
    {
        lock (clients)
        {
            offline = false;
        }
    }

    private async Task AcceptAsync(string host, int port, CancellationToken ct)
    {
        var sessions = new List<Task>();
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                lock (clients)
                {
                    if (offline)
                    {
                        client.Dispose();
                        continue;
                    }

                    clients.Add(client);
                }

                sessions.Add(ForwardAsync(client, host, port, ct));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            await Task.WhenAll(sessions);
        }
    }

    private async Task ForwardAsync(TcpClient client, string host, int port, CancellationToken ct)
    {
        using var server = new TcpClient();
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await server.ConnectAsync(host, port, ct);
            var downstream = client.GetStream();
            var upstream = server.GetStream();
            var send = downstream.CopyToAsync(upstream, session.Token);
            var receive = upstream.CopyToAsync(downstream, session.Token);
            await Task.WhenAny(send, receive);
            await session.CancelAsync();
            await Task.WhenAll(send, receive);
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // Both a deliberate reset and a normal client close can interrupt a pending copy.
        }
        finally
        {
            lock (clients)
            {
                clients.Remove(client);
            }
            client.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        await accepting;
        listener.Dispose();
        lifetime.Dispose();
    }
}
