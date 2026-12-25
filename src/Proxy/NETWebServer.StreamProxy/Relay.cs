using System.Runtime.CompilerServices;
using NETWebServer.Core;
using NETWebServer.Http;
using NETWebServer.Net;

namespace NETWebServer.StreamProxy;

/// <summary>
/// Passes bytes between a client and a server in both directions. While nothing is sent it uses no
/// buffer. One side cannot fill the memory if the other is slow, because each direction reads only
/// after it has written.
/// </summary>
internal sealed class Relay : ITimeoutHandler
{
    /// <summary>After so many pieces without a pause another session may use the thread.</summary>
    private const int MaxInTurn = 32;

    private readonly HttpServices _services;
    private readonly long _timeoutMs;
    private readonly bool _halfClose;
    private readonly TimerNode _timer;
    private readonly Lock _lock = new();
    private long _lastActivity = Environment.TickCount64;
    private bool _ended;

    /// <param name="client">The client.</param>
    /// <param name="server">The server.</param>
    /// <param name="services">Buffers and timers.</param>
    /// <param name="timeoutMs">Ends the session if nothing was sent for this time.</param>
    /// <param name="halfClose">Whether the session goes on after one side has finished sending.</param>
    public Relay(Transport client, Transport server, HttpServices services, long timeoutMs, bool halfClose)
    {
        _services = services;
        _timeoutMs = timeoutMs;
        _halfClose = halfClose;
        _timer = new TimerNode(this);
        FromClient = new Direction(client, server);
        FromServer = new Direction(server, client);
    }

    public Direction FromClient { get; }

    public Direction FromServer { get; }

    public long StartedAt { get; } = PreciseTime.Milliseconds;

    /// <summary>When the server sent something for the first time, or zero.</summary>
    public long FirstByteAt => FromServer.FirstByteAt;

    public long EndedAt { get; private set; }

    /// <summary>Whether the session ended because there was no buffer.</summary>
    public bool IsOutOfMemory { get; private set; }

    public async Task RunAsync()
    {
        FromClient.From.AllowBothDirections();
        _services.Timers.Schedule(_timer, _timeoutMs);
        try
        {
            Task<bool> up = CopyAsync(FromClient).AsTask();
            Task<bool> down = CopyAsync(FromServer).AsTask();
            bool isClean = await (await Task.WhenAny(up, down).ConfigureAwait(false)).ConfigureAwait(false);
            if (isClean && _halfClose)
            {
                await Task.WhenAll(up, down).ConfigureAwait(false);
            }

            Close();
            await Task.WhenAll(up, down).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                _ended = true;
            }

            _services.Timers.Remove(_timer);
            EndedAt = PreciseTime.Milliseconds;
        }
    }

    /// <summary>Resets both connections. It may come from any thread.</summary>
    public void Abort()
    {
        lock (_lock)
        {
            if (!_ended)
            {
                FromClient.From.Abort();
                FromServer.From.Abort();
            }
        }
    }

    void ITimeoutHandler.OnTimeout()
    {
        lock (_lock)
        {
            // The connections may be gone after the end.
            if (_ended)
            {
                return;
            }

            long left = Volatile.Read(ref _lastActivity) + _timeoutMs - Environment.TickCount64;
            if (left > 0)
            {
                _services.Timers.Schedule(_timer, left);
            }
            else
            {
                Close();
            }
        }
    }

    private void Close()
    {
        FromClient.From.Close();
        FromServer.From.Close();
    }

    /// <summary>Copies until the end. Returns whether the sender has finished properly and everything has arrived.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> CopyAsync(Direction direction)
    {
        int inTurn = 0;
        while (true)
        {
            ValueTask<IoResult> waiting = direction.From.WaitForDataAsync();
            inTurn = waiting.IsCompleted ? inTurn + 1 : 0;
            if (await waiting.ConfigureAwait(false) is { Ok: false })
            {
                return false;
            }

            if (!_services.Buffers.TryRent(BufferSize.Medium, out BufferLease buffer))
            {
                IsOutOfMemory = true;
                return false;
            }

            try
            {
                IoResult received = await direction.From.ReceiveAsync(buffer.Memory).ConfigureAwait(false);
                if (!received.Ok)
                {
                    return false;
                }

                if (received.Bytes == 0)
                {
                    break;
                }

                direction.CountReceived(received.Bytes);
                Touch();
                for (int sent = 0; sent < received.Bytes;)
                {
                    IoResult result = await direction.To.SendAsync(buffer.Memory[sent..received.Bytes]).ConfigureAwait(false);
                    if (!result.Ok || result.Bytes == 0)
                    {
                        return false;
                    }

                    sent += result.Bytes;
                    direction.CountSent(result.Bytes);
                    Touch();
                }
            }
            finally
            {
                buffer.Return();
            }

            if (inTurn >= MaxInTurn)
            {
                inTurn = 0;
                await Task.Yield();
            }
        }

        await direction.To.ShutdownSendAsync().ConfigureAwait(false);
        return true;
    }

    private void Touch() => Volatile.Write(ref _lastActivity, Environment.TickCount64);

    /// <summary>One direction, with what has gone through it.</summary>
    internal sealed class Direction(Transport from, Transport to)
    {
        private long _received;
        private long _sent;

        public Transport From => from;

        public Transport To => to;

        public long Received => Volatile.Read(ref _received);

        public long Sent => Volatile.Read(ref _sent);

        public long FirstByteAt { get; private set; }

        public void CountReceived(int bytes)
        {
            if (_received == 0)
            {
                FirstByteAt = PreciseTime.Milliseconds;
            }

            Volatile.Write(ref _received, _received + bytes);
        }

        public void CountSent(int bytes) => Volatile.Write(ref _sent, _sent + bytes);
    }
}
