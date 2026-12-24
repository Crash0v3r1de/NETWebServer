using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NETWebServer.Bench.Runner.Load;

internal enum BackgroundKind
{
    None,

    /// <summary>Connections that made one request and then stay open.</summary>
    Idle,

    /// <summary>Half read a large response slowly, half send an upload slowly.</summary>
    SlowClients,

    /// <summary>Attack A1: request headers sent a few bytes at a time, never finished.</summary>
    SlowHeaders,

    /// <summary>Attack A2: connections opened and dropped as fast as possible.</summary>
    ConnectionFlood,

    /// <summary>Attack A3: requests with far more header data than the limit.</summary>
    OversizedHeaders,
}

/// <summary>
/// Clients that run next to the normal traffic. They only ever connect to the test subject, whose
/// address <see cref="TargetGuard"/> has checked.
/// </summary>
internal sealed class Background : IAsyncDisposable
{
    // Below the range most systems use for outgoing connections, so that the load tool keeps its ports.
    private const int FirstPort = 2_000;

    private readonly IPEndPoint _server;
    private readonly BackgroundKind _kind;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<RawConnection> _idle = [];
    private readonly List<Task> _tasks = [];
    private readonly byte[] _hello;
    private readonly Lazy<byte[]> _oversized;
    private long _actions;
    private long _refused;

    private Background(IPEndPoint server, BackgroundKind kind)
    {
        _server = server;
        _kind = kind;
        _oversized = new Lazy<byte[]>(OversizedRequest);
        _hello = Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: {server}\r\n\r\n");
    }

    /// <summary>What was done: connections opened, or requests sent.</summary>
    public long Actions => Interlocked.Read(ref _actions);

    /// <summary>How often the server refused or closed the connection.</summary>
    public long Refused => Interlocked.Read(ref _refused);

    /// <summary>Returns when the clients are in place.</summary>
    public static async Task<Background> StartAsync(IPEndPoint server, BackgroundKind kind, int count, CancellationToken stop)
    {
        var background = new Background(server, kind);
        try
        {
            if (kind == BackgroundKind.Idle)
            {
                await background.OpenIdleAsync(count, stop);
            }
            else
            {
                background.StartClients(count);
            }
        }
        catch
        {
            await background.DisposeAsync();
            throw;
        }

        return background;
    }

    /// <summary>How many idle connections the server still keeps open.</summary>
    public int CountOpen() => _idle.Count(c => c.IsAlive);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await Task.WhenAll(_tasks);
        _idle.ForEach(c => c.Dispose());
        _stop.Dispose();
    }

    private async Task OpenIdleAsync(int count, CancellationToken stop)
    {
        // Ports are chosen here because one address has fewer automatic ports than some tests need.
        int port = FirstPort - 1;
        IPAddress local = LocalAddress();
        await Parallel.ForEachAsync(Enumerable.Range(0, count), new ParallelOptions { MaxDegreeOfParallelism = 64, CancellationToken = stop }, async (_, token) =>
        {
            var connection = new RawConnection(_server, bufferSize: 512);
            while (true)
            {
                int next = Interlocked.Increment(ref port);
                if (next > IPEndPoint.MaxPort)
                {
                    throw new LoadToolException($"this machine could not open {count} connections; {Actions} are open");
                }

                try
                {
                    await connection.ConnectAsync(new IPEndPoint(local, next), token);
                    break;
                }
                catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied or SocketError.AddressNotAvailable)
                {
                    // Some other program uses this port.
                }
            }

            await connection.SendAsync(_hello, token);
            await connection.ReadResponseAsync(token);
            Interlocked.Increment(ref _actions);
            lock (_idle)
            {
                _idle.Add(connection);
            }
        });
    }

    /// <summary>The address this machine uses to reach the server.</summary>
    private IPAddress LocalAddress()
    {
        using var probe = new Socket(_server.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        probe.Connect(_server);
        return ((IPEndPoint)probe.LocalEndPoint!).Address;
    }

    private void StartClients(int count)
    {
        for (int i = 0; i < count; i++)
        {
            bool even = i % 2 == 0;
            Func<RawConnection, CancellationToken, Task> act = _kind switch
            {
                BackgroundKind.SlowClients => even ? ReadSlowlyAsync : UploadSlowlyAsync,
                BackgroundKind.SlowHeaders => SendHeadersSlowlyAsync,
                BackgroundKind.ConnectionFlood => (_, _) => Task.CompletedTask,
                BackgroundKind.OversizedHeaders => SendOversizedHeadersAsync,
                _ => throw new InvalidOperationException($"no client for {_kind}"),
            };
            _tasks.Add(Task.Run(() => RepeatAsync(act, _stop.Token)));
        }
    }

    private async Task RepeatAsync(Func<RawConnection, CancellationToken, Task> act, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            using var connection = new RawConnection(_server);
            try
            {
                await connection.ConnectAsync(stop: stop);
                Interlocked.Increment(ref _actions);
                await act(connection, stop);
            }
            catch (Exception e) when (e is IOException or SocketException)
            {
                Interlocked.Increment(ref _refused);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task ReadSlowlyAsync(RawConnection connection, CancellationToken stop)
    {
        await connection.SendAsync(Encoding.ASCII.GetBytes($"GET /10m HTTP/1.1\r\nHost: {_server}\r\n\r\n"), stop);
        while (true)
        {
            await connection.ReceiveSomeAsync(1024, stop);
            await Task.Delay(100, stop);
        }
    }

    private async Task UploadSlowlyAsync(RawConnection connection, CancellationToken stop)
    {
        const int Length = 1 << 20;
        await connection.SendAsync(Encoding.ASCII.GetBytes($"POST /upload HTTP/1.1\r\nHost: {_server}\r\nContent-Length: {Length}\r\n\r\n"), stop);
        byte[] piece = RequestFile.Body(1024);
        for (int sent = 0; sent < Length; sent += piece.Length)
        {
            await connection.SendAsync(piece, stop);
            await Task.Delay(100, stop);
        }

        await connection.ReadResponseAsync(stop);
    }

    private async Task SendHeadersSlowlyAsync(RawConnection connection, CancellationToken stop)
    {
        await connection.SendAsync(Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: {_server}\r\n"), stop);
        for (int i = 0; ; i++)
        {
            await Task.Delay(500, stop);
            await connection.SendAsync(Encoding.ASCII.GetBytes($"X-{i}: a\r\n"), stop);
        }
    }

    private async Task SendOversizedHeadersAsync(RawConnection connection, CancellationToken stop)
    {
        await connection.SendAsync(_oversized.Value, stop);
        if (await connection.ReadResponseAsync(stop) != 200)
        {
            Interlocked.Increment(ref _refused);
        }
    }

    private byte[] OversizedRequest()
    {
        var head = new StringBuilder($"GET / HTTP/1.1\r\nHost: {_server}\r\n");
        for (int i = 0; head.Length < 1 << 20; i++)
        {
            head.Append($"X-{i}: ").Append('a', 4000).Append("\r\n");
        }

        return Encoding.ASCII.GetBytes(head.Append("\r\n").ToString());
    }
}

/// <summary>Load and attacks may only go to this machine or a private network.</summary>
internal static class TargetGuard
{
    public static bool IsAllowed(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) || address.IsIPv6UniqueLocal || address.IsIPv6LinkLocal)
        {
            return true;
        }

        byte[] b = address.GetAddressBytes();
        return b.Length == 4 && (b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and < 32) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254));
    }
}
