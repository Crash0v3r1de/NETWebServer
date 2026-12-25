using System.Runtime.CompilerServices;
using NETWebServer.Core;
using NETWebServer.Http;
using NETWebServer.Net;
using NETWebServer.Upstream;

namespace NETWebServer.Proxy;

/// <summary>
/// Passes bytes in both directions after a change of protocol. While nothing happens it holds no
/// buffers, because most WebSocket connections are idle most of the time.
/// </summary>
internal sealed class Tunnel : ITimeoutHandler
{
    private readonly HttpExchange _exchange;
    private readonly IClientTunnel _client;
    private readonly Transport _server;
    private readonly long _timeoutMs;
    private readonly TimerNode _timer;
    private readonly Lock _lock = new();
    private bool _ended;
    private long _lastActivity = Environment.TickCount64;

    private Tunnel(HttpExchange exchange, IClientTunnel client, Transport server, long timeoutMs)
    {
        _exchange = exchange;
        _client = client;
        _server = server;
        _timeoutMs = timeoutMs;
        _timer = new TimerNode(this);
    }

    /// <summary>Runs until one side closes, or until nothing was sent for the given time.</summary>
    public static async ValueTask<PhaseResult> RunAsync(HttpExchange exchange, UpstreamConnection connection, long timeoutMs)
    {
        int headLength = connection.Response.Consumed;
        IClientTunnel client = await exchange.UpgradeAsync().ConfigureAwait(false);
        ReadOnlyMemory<byte> early = connection.TakeRest()[headLength..];
        if (early.IsEmpty || await client.SendAsync(early).ConfigureAwait(false))
        {
            connection.ReleaseBuffer();
            var tunnel = new Tunnel(exchange, client, connection.BeginTunnel(), timeoutMs);
            await tunnel.RunAsync().ConfigureAwait(false);
        }

        return PhaseResult.Done;
    }

    void ITimeoutHandler.OnTimeout()
    {
        lock (_lock)
        {
            // The connections belong to somebody else after the end.
            if (_ended)
            {
                return;
            }

            long left = Volatile.Read(ref _lastActivity) + _timeoutMs - Environment.TickCount64;
            if (left > 0)
            {
                _exchange.Services.Timers.Schedule(_timer, left);
            }
            else
            {
                CloseBoth();
            }
        }
    }

    private async Task RunAsync()
    {
        TimerWheel timers = _exchange.Services.Timers;
        timers.Schedule(_timer, _timeoutMs);
        try
        {
            Task up = FromClientAsync().AsTask();
            Task down = FromServerAsync().AsTask();

            // As in nginx, the end of one direction ends the connection.
            await Task.WhenAny(up, down).ConfigureAwait(false);
            if (down.IsCompleted)
            {
                await _client.ShutdownSendAsync().ConfigureAwait(false);
            }
            else
            {
                await _server.ShutdownSendAsync().ConfigureAwait(false);
            }

            CloseBoth();
            await Task.WhenAll(up, down).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                _ended = true;
            }

            timers.Remove(_timer);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask FromClientAsync()
    {
        while (await _client.WaitForDataAsync().ConfigureAwait(false) is { Ok: true }
            && _exchange.Services.Buffers.TryRent(BufferSize.Medium, out BufferLease buffer))
        {
            try
            {
                IoResult received = await _client.ReceiveAsync(buffer.Memory).ConfigureAwait(false);
                if (!received.Ok || received.Bytes == 0)
                {
                    return;
                }

                Touch();
                for (int sent = 0; sent < received.Bytes;)
                {
                    IoResult result = await _server.SendAsync(buffer.Memory[sent..received.Bytes]).ConfigureAwait(false);
                    if (!result.Ok || result.Bytes == 0)
                    {
                        return;
                    }

                    sent += result.Bytes;
                    Touch();
                }
            }
            finally
            {
                buffer.Return();
            }
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask FromServerAsync()
    {
        while (await _server.WaitForDataAsync().ConfigureAwait(false) is { Ok: true }
            && _exchange.Services.Buffers.TryRent(BufferSize.Medium, out BufferLease buffer))
        {
            try
            {
                IoResult received = await _server.ReceiveAsync(buffer.Memory).ConfigureAwait(false);
                if (!received.Ok || received.Bytes == 0)
                {
                    return;
                }

                Touch();
                if (!await _client.SendAsync(buffer.Memory[..received.Bytes]).ConfigureAwait(false))
                {
                    return;
                }

                Touch();
            }
            finally
            {
                buffer.Return();
            }
        }
    }

    private void Touch() => Volatile.Write(ref _lastActivity, Environment.TickCount64);

    private void CloseBoth()
    {
        _client.Close();
        _server.Close();
    }
}
