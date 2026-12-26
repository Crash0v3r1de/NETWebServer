using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using NETWebServer.Core;
using NETWebServer.Net;
using NETWebServer.Net.Tls;
using NETWebServer.Platform;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Upstream;

/// <summary>What went wrong with a server behind the proxy.</summary>
public enum UpstreamProblem
{
    None,

    /// <summary>No connection could be made, or it broke.</summary>
    Error,

    /// <summary>The server did not do its part in time.</summary>
    Timeout,

    /// <summary>The response was not valid HTTP.</summary>
    InvalidResponse,

    /// <summary>The memory budget is used up. The server is not to blame.</summary>
    NoMemory,

    /// <summary>This machine cannot open another connection now. The server is not to blame.</summary>
    LocalLimit,
}

public static class UpstreamProblems
{
    /// <summary>
    /// Whether the problem says something about the server. A server that is taken out of use
    /// because of a shortage on this machine would turn a short shortage into an outage.
    /// </summary>
    public static bool IsServersFault(this UpstreamProblem problem) =>
        problem is not (UpstreamProblem.None or UpstreamProblem.NoMemory or UpstreamProblem.LocalLimit);

    /// <summary>What a failed attempt to connect means, and an explanation for the log.</summary>
    public static (UpstreamProblem Problem, string Reason) Explain(SocketError error) => error switch
    {
        SocketError.TimedOut => (UpstreamProblem.Timeout, "it did not accept the connection in time"),

        // Windows says the first and Linux the second when every local port is taken.
        SocketError.AddressAlreadyInUse or SocketError.AddressNotAvailable =>
            (UpstreamProblem.LocalLimit, "this machine has no free port for another connection to it; a higher \"keepalive\" in the upstream needs fewer"),
        SocketError.TooManyOpenSockets or SocketError.NoBufferSpaceAvailable or SocketError.ProcessLimit =>
            (UpstreamProblem.LocalLimit, $"this machine cannot open another connection: {error}"),
        _ => (UpstreamProblem.Error, $"cannot connect: {error}"),
    };
}

/// <param name="Connection">The open connection, or null.</param>
/// <param name="Problem">What went wrong otherwise.</param>
/// <param name="Reason">An explanation for the log.</param>
public readonly record struct ConnectResult(UpstreamConnection? Connection, UpstreamProblem Problem, string? Reason);

/// <summary>
/// A connection to a server behind the proxy, which carries one request after another. It is used
/// by one request at a time. After any problem it can only be disposed.
/// </summary>
public sealed class UpstreamConnection : ITimeoutHandler, IDisposable
{
    /// <summary>Charged to the memory budget for each connection.</summary>
    public const int BytesPerConnection = 4 * 1024;

    /// <summary>The most header lines in a response.</summary>
    public const int MaxHeaders = 200;

    /// <summary>Responses such as 103 may come before the real one, but not without end.</summary>
    private const int MaxInterim = 16;

    /// <summary>How often an idle connection is looked at, so that one the server has closed does not stay for long.</summary>
    private const long IdleCheckMs = 5000;

    private readonly UpstreamServices _services;
    private readonly TlsClient? _tls;
    private readonly string _tlsName;
    private readonly Transport _transport;
    private readonly TimerNode _timer;
    private TimerNode? _sendTimer;
    private readonly Func<Transport, BufferPool, Translator>? _wrap;
    private readonly Http1ResponseParser _parser = new(MaxHeaders);
    private readonly long _openedAt = Environment.TickCount64;
    private volatile bool _idle;
    private volatile bool _late;
    private bool _ended;
    private bool _disposed;
    private int _requests;

    // Received bytes that are not used yet are at _start.._end.
    private BufferLease _input;
    private int _start;
    private int _end;

    private ChunkedDecoder _chunks;
    private ResponseBody _body;
    private long _remaining;

    private UpstreamConnection(Peer peer, UpstreamServices services, TlsClient? tls, string tlsName, Transport transport, Func<Transport, BufferPool, Translator>? wrap)
    {
        Peer = peer;
        _services = services;
        _tls = tls;
        _tlsName = tlsName;
        _wrap = wrap;
        Translator = wrap?.Invoke(transport, services.Buffers);
        _transport = Translator ?? transport;
        _timer = new TimerNode(this);
    }

    public Peer Peer { get; }

    /// <summary>What stands between the server's protocol and HTTP, or null if the server speaks HTTP.</summary>
    public Translator? Translator { get; }

    /// <summary>What went wrong, once something has.</summary>
    public UpstreamProblem Problem { get; private set; }

    /// <summary>An explanation of <see cref="Problem"/> for the log.</summary>
    public string? Reason { get; private set; }

    /// <summary>Whether it carried another request before this one.</summary>
    public bool IsReused => _requests > 1;

    /// <summary>Bytes received for the current request.</summary>
    public long BytesReceived { get; private set; }

    /// <summary>Bytes sent for the current request.</summary>
    public long BytesSent { get; private set; }

    /// <summary>The status and headers. Valid after <see cref="ReadHeadAsync"/> and until <see cref="BeginBody"/>.</summary>
    public Http1ResponseParser Response => _parser;

    /// <summary>The bytes that <see cref="Response"/> points into.</summary>
    public ReadOnlySpan<byte> Head => _input.Span[_start.._end];

    /// <summary>Whether the response has been read to its end.</summary>
    public bool IsBodyDone => _body == ResponseBody.None;

    internal long IdleSince { get; private set; }

    /// <summary>Whether another request can use the connection.</summary>
    private bool CanKeep =>
        Problem == UpstreamProblem.None && !_late && !_ended && IsBodyDone && _start == _end
        && (Translator?.CanReuse ?? _parser.KeepAlive) && _parser.Status >= 200
        && _requests < Peer.Group.Settings.RequestsPerConnection
        && Environment.TickCount64 - _openedAt < Peer.Group.Settings.MaxAge.TotalMilliseconds;

    internal static async ValueTask<ConnectResult> OpenAsync(Peer peer, UpstreamServices services, TlsClient? tls, string tlsName, long timeoutMs, Func<Transport, BufferPool, Translator>? wrap, EndPoint? address = null, ReadOnlyMemory<byte> preface = default)
    {
        if (!services.Budget.TryCharge(MemoryUse.Connections, BytesPerConnection))
        {
            return new ConnectResult(null, UpstreamProblem.NoMemory, "the memory budget is used up");
        }

        long started = Environment.TickCount64;
        (Transport? opened, UpstreamProblem problem, string? reason) = await ConnectAsync(address ?? peer.Address, services.Timers, timeoutMs).ConfigureAwait(false);
        if (opened is not { } transport)
        {
            services.Budget.Release(MemoryUse.Connections, BytesPerConnection);
            return new ConnectResult(null, problem, reason);
        }

        // It is short, and nothing was sent before it, so the system takes it at once.
        while (!preface.IsEmpty)
        {
            IoResult sent = await transport.SendAsync(preface).ConfigureAwait(false);
            if (!sent.Ok || sent.Bytes == 0)
            {
                transport.Dispose();
                services.Budget.Release(MemoryUse.Connections, BytesPerConnection);
                return new ConnectResult(null, UpstreamProblem.Error, "the connection was closed at once");
            }

            preface = preface[sent.Bytes..];
        }

        if (tls is not null)
        {
            transport = new TlsClientTransport(transport, tls, tlsName, services.Budget);
        }

        var connection = new UpstreamConnection(peer, services, tls, tlsName, transport, wrap);
        if (tls is not null)
        {
            // The handshake is part of connecting and shares its time.
            services.Timers.Schedule(connection._timer, Math.Max(timeoutMs - (Environment.TickCount64 - started), 1));
            OpenResult open = await transport.OpenAsync().ConfigureAwait(false);
            if (!connection.StopTimer() || !open.Ok)
            {
                connection.Dispose();
                return connection._late
                    ? new ConnectResult(null, UpstreamProblem.Timeout, "the TLS handshake took too long")
                    : new ConnectResult(null, UpstreamProblem.Error, $"the TLS handshake failed: {open.Problem}");
            }
        }

        if (connection.Translator?.Start() is { } refused)
        {
            connection.Dispose();
            return new ConnectResult(null, UpstreamProblem.Error, refused);
        }

        connection.BeginRequest();
        return new ConnectResult(connection, UpstreamProblem.None, null);
    }

    private static async ValueTask<(Transport? Transport, UpstreamProblem Problem, string? Reason)> ConnectAsync(EndPoint address, TimerWheel timers, long timeoutMs)
    {
        if (address is PipeEndPoint pipe && OperatingSystem.IsWindows())
        {
            (PipeTransport? connected, PipeError problem) = await PipeTransport.ConnectAsync(pipe, timeoutMs).ConfigureAwait(false);
            return problem switch
            {
                PipeError.None => (connected, UpstreamProblem.None, null),
                PipeError.Busy => (null, UpstreamProblem.Timeout, UpstreamProblems.Explain(SocketError.TimedOut).Reason),
                PipeError.NotFound => (null, UpstreamProblem.Error, "cannot connect: nothing has created the pipe; is the service running?"),
                PipeError.Denied => (null, UpstreamProblem.Error, "cannot connect: this account may not use the pipe"),
                PipeError.WrongOwner => (null, UpstreamProblem.Error, "the pipe was created by another account than expected, so nothing was sent to it"),
                _ => (null, UpstreamProblem.Error, "cannot connect to the pipe"),
            };
        }

        (Socket? socket, SocketError error) = await Connector.ConnectAsync(address, timers, timeoutMs).ConfigureAwait(false);
        if (socket is not null)
        {
            return (new SocketTransport(socket), UpstreamProblem.None, null);
        }

        (UpstreamProblem kind, string explanation) = UpstreamProblems.Explain(error);
        return (null, kind, explanation);
    }

    void ITimeoutHandler.OnTimeout()
    {
        if (!_idle)
        {
            _late = true;
            _transport.Abort();
            return;
        }

        long left = IdleSince + (long)Peer.Group.Settings.IdleTimeout.TotalMilliseconds - Environment.TickCount64;
        if (left > 0 && !_transport.IsReadable(out _))
        {
            _services.Timers.Schedule(_timer, Math.Min(left, IdleCheckMs));
        }
        else if (Peer.Group.TryRemoveIdle(this))
        {
            Dispose();
        }
    }

    /// <summary>Ends any operation in progress with an error. It may be called from any thread.</summary>
    public void Abort() => _transport.Abort();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _services.Timers.Remove(_timer);
        if (_sendTimer is not null)
        {
            _services.Timers.Remove(_sendTimer);
        }

        _transport.Dispose();
        _input.Return();
        _input = default;
        _services.Budget.Release(MemoryUse.Connections, BytesPerConnection);
    }

    /// <summary>Call this at the end of a request instead of <see cref="Dispose"/>. It keeps the connection if that is safe.</summary>
    /// <param name="mayKeep">False if the request itself was not finished, so that the connection cannot be used again.</param>
    public void Finish(bool mayKeep)
    {
        if (mayKeep && CanKeep)
        {
            ReleaseBuffer();
            Peer.Group.Keep(this);
        }
        else
        {
            Dispose();
        }
    }

    // --- Request ---

    /// <summary>
    /// Whether the server has already answered or closed the connection while the request is still
    /// being sent. With TLS this is not known, because other messages arrive as well. Applications
    /// may answer while they still read, so for them it is always false.
    /// </summary>
    public bool HasEarlyAnswer => Translator is null ? _tls is null && _transport.IsReadable(out _) : Translator.HasFullAnswer;

    /// <summary>Sends part of a request. Returns false if that failed; there may still be a response that explains why.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<bool> SendAsync(ReadOnlyMemory<byte> data, long timeoutMs)
    {
        while (!data.IsEmpty)
        {
            ValueTask<IoResult> pending = _transport.SendAsync(data);
            bool wait = !pending.IsCompleted;
            if (wait)
            {
                _services.Timers.Schedule(_timer, timeoutMs);
            }

            IoResult result = await pending.ConfigureAwait(false);
            if (wait && !StopTimer())
            {
                return Fail(UpstreamProblem.Timeout, "it did not take the request in time");
            }

            BytesSent += Math.Max(result.Bytes, 0);
            if (!result.Ok || result.Bytes == 0)
            {
                return Fail(UpstreamProblem.Error, $"sending the request failed: {result.Error}");
            }

            data = data[result.Bytes..];
        }

        return true;
    }

    /// <summary>
    /// The same while another flow reads the response, for protocols that allow it. A failure ends
    /// the connection, and the flow that reads finds out why.
    /// </summary>
    public async ValueTask<bool> SendWhileReadingAsync(ReadOnlyMemory<byte> data, long timeoutMs)
    {
        _sendTimer ??= new TimerNode(this);
        while (!data.IsEmpty)
        {
            _services.Timers.Schedule(_sendTimer, timeoutMs);
            IoResult result = await _transport.SendAsync(data).ConfigureAwait(false);
            if (!TimerWheel.Cancel(_sendTimer) || !result.Ok || result.Bytes == 0)
            {
                return false;
            }

            BytesSent += result.Bytes;
            data = data[result.Bytes..];
        }

        return true;
    }

    // --- Response ---

    /// <summary>
    /// Reads the head of the final response and skips informational ones. Returns false with a
    /// <see cref="Problem"/> if there is none.
    /// </summary>
    /// <param name="timeoutMs">The longest wait for more bytes.</param>
    /// <param name="maxHeadBytes">The largest head to accept.</param>
    /// <param name="mayUpgrade">Whether the request asked for another protocol, so that 101 is a valid answer.</param>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<bool> ReadHeadAsync(long timeoutMs, int maxHeadBytes, bool mayUpgrade)
    {
        // After a failed send there may still be an answer.
        Problem = _late ? Problem : UpstreamProblem.None;
        for (int interim = 0; interim <= MaxInterim; interim++)
        {
            _parser.Reset(isCgi: Translator is { IsCgi: true });
            ParseStatus status;
            while ((status = _parser.Parse(_input.IsEmpty ? default : _input.Span[_start.._end], maxHeadBytes)) == ParseStatus.NeedMore)
            {
                if (!MakeRoom() || !await ReceiveAsync(timeoutMs).ConfigureAwait(false))
                {
                    return false;
                }
            }

            if (status == ParseStatus.Error)
            {
                return Fail(UpstreamProblem.InvalidResponse, $"it sent an invalid response: {_parser.Error}");
            }

            if (_parser.Status >= 200)
            {
                return true;
            }

            if (_parser.Status == 101)
            {
                return mayUpgrade || Fail(UpstreamProblem.InvalidResponse, "it changed the protocol without being asked");
            }

            _start += _parser.Consumed;
        }

        return Fail(UpstreamProblem.InvalidResponse, "it sent too many informational responses");
    }

    /// <summary>Goes on from the head to the body. The head cannot be read any more after the next read.</summary>
    /// <param name="toHead">Whether the request was HEAD.</param>
    public ResponseBody BeginBody(bool toHead)
    {
        _start += _parser.Consumed;
        _body = _parser.BodyOf(toHead);
        _remaining = _parser.ContentLength;
        _chunks = new ChunkedDecoder();
        return _body;
    }

    /// <summary>
    /// Reads the next part of the body. It is valid until the next call. Empty means the end, or a
    /// <see cref="Problem"/>.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<ReadOnlyMemory<byte>> ReadBodyAsync(long timeoutMs)
    {
        while (_body != ResponseBody.None)
        {
            if (_start < _end)
            {
                ReadOnlyMemory<byte> part = Take();
                if (!part.IsEmpty)
                {
                    return part;
                }

                continue;
            }

            _start = 0;
            _end = 0;
            if (_input.Length < BufferPool.MediumBytes)
            {
                // A full-size buffer only for bodies that did not arrive together with the head.
                _input.Return();
                _input = default;
                if (!_services.Buffers.TryRent(BufferSize.Medium, out _input))
                {
                    Fail(UpstreamProblem.NoMemory, "the memory budget is used up");
                    return default;
                }
            }

            if (!await ReceiveAsync(timeoutMs).ConfigureAwait(false))
            {
                return default;
            }
        }

        return default;
    }

    // --- After a change of protocol ---

    /// <summary>The bytes that arrived right after the head of the 101 response.</summary>
    public ReadOnlyMemory<byte> TakeRest()
    {
        ReadOnlyMemory<byte> rest = _input.IsEmpty ? default : _input.Memory[_start.._end];
        _start = _end;
        return rest;
    }

    /// <summary>Gives the buffer back once the result of <see cref="TakeRest"/> is not needed any more.</summary>
    public void ReleaseBuffer()
    {
        _input.Return();
        _input = default;
        _start = 0;
        _end = 0;
    }

    /// <summary>The connection itself, for reading and writing in both directions.</summary>
    public Transport BeginTunnel()
    {
        _transport.AllowBothDirections();
        return _transport;
    }

    // --- Waiting for the next request ---

    internal bool Fits(TlsClient? tls, string tlsName, Func<Transport, BufferPool, Translator>? wrap) => wrap == _wrap && ReferenceEquals(tls, _tls) && (tls is null || tlsName == _tlsName);

    internal void Sleep()
    {
        IdleSince = Environment.TickCount64;
        _idle = true;
        _services.Timers.Schedule(_timer, Math.Min((long)Peer.Group.Settings.IdleTimeout.TotalMilliseconds, IdleCheckMs));
    }

    /// <summary>Gets ready for another request. Returns false if the connection cannot be used.</summary>
    internal bool TryWake()
    {
        bool inTime = StopTimer();
        _idle = false;

        // Nothing was asked for, so anything to read is the end or an answer that belongs to nobody.
        if (!inTime || _transport.IsReadable(out _))
        {
            return false;
        }

        BeginRequest();
        return true;
    }

    private void BeginRequest()
    {
        _requests++;
        BytesReceived = 0;
        BytesSent = 0;
        _body = ResponseBody.None;
        _parser.Reset(isCgi: Translator is { IsCgi: true });
    }

    // --- Details ---

    /// <summary>Takes body data out of the input. Empty if there was only framing.</summary>
    private ReadOnlyMemory<byte> Take()
    {
        ReadOnlyMemory<byte> available = _input.Memory[_start.._end];
        switch (_body)
        {
            case ResponseBody.KnownLength:
                available = available[..(int)Math.Min(available.Length, _remaining)];
                _start += available.Length;
                _remaining -= available.Length;
                _body = _remaining == 0 ? ResponseBody.None : _body;
                return available;

            case ResponseBody.UntilClose:
                _start = _end;
                return available;

            default:
                ChunkStatus status = _chunks.Read(available.Span, out int consumed, out Range data);
                _start += consumed;
                if (status == ChunkStatus.Data)
                {
                    return available[data];
                }

                if (status == ChunkStatus.Error)
                {
                    Fail(UpstreamProblem.InvalidResponse, $"it sent an invalid chunked body: {_chunks.Error}");
                }
                else if (status == ChunkStatus.Done)
                {
                    _body = ResponseBody.None;
                }

                return default;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> ReceiveAsync(long timeoutMs)
    {
        ValueTask<IoResult> pending = _transport.ReceiveAsync(_input.Memory[_end..]);
        bool wait = !pending.IsCompleted;
        if (wait)
        {
            _services.Timers.Schedule(_timer, timeoutMs);
        }

        IoResult result = await pending.ConfigureAwait(false);
        if (wait && !StopTimer())
        {
            return Fail(UpstreamProblem.Timeout, "it did not send a response in time");
        }

        if (result.Ok && result.Bytes > 0)
        {
            _end += result.Bytes;
            BytesReceived += result.Bytes;
            return true;
        }

        if (result.Ok && _body == ResponseBody.UntilClose)
        {
            // The only sign that such a body is complete. The connection is over as well.
            _body = ResponseBody.None;
            _ended = true;
            return true;
        }

        if (_late)
        {
            // The time for sending was up.
            return Fail(UpstreamProblem.Timeout, "it did not take the request in time");
        }

        if (Translator?.Problem is { } broken)
        {
            return Fail(UpstreamProblem.InvalidResponse, broken);
        }

        return Fail(UpstreamProblem.Error, result.Ok ? "it closed the connection too early" : $"receiving the response failed: {result.Error}");
    }

    private bool MakeRoom()
    {
        if (_input.IsEmpty)
        {
            return _services.Buffers.TryRent(BufferSize.Small, out _input) || Fail(UpstreamProblem.NoMemory, "the memory budget is used up");
        }

        if (_end < _input.Length)
        {
            return true;
        }

        int length = _end - _start;
        if (_start > 0)
        {
            _input.Memory[_start.._end].CopyTo(_input.Memory);
        }
        else
        {
            BufferSize next = _input.Length == BufferPool.SmallBytes ? BufferSize.Medium : BufferSize.Large;
            if (!_services.Buffers.TryRent(next, out BufferLease larger))
            {
                return Fail(UpstreamProblem.NoMemory, "the memory budget is used up");
            }

            _input.Memory[.._end].CopyTo(larger.Memory);
            _input.Return();
            _input = larger;
        }

        _start = 0;
        _end = length;
        return true;
    }

    /// <summary>Returns false if the time was up. The connection is or will be closed then.</summary>
    private bool StopTimer()
    {
        if (TimerWheel.Cancel(_timer))
        {
            return true;
        }

        _late = true;
        return false;
    }

    private bool Fail(UpstreamProblem problem, string reason)
    {
        Debug.Assert(problem != UpstreamProblem.None, "a failure needs a problem");
        Problem = problem;
        Reason = reason;

        // Ends every loop that reads a body.
        _body = ResponseBody.None;
        return false;
    }
}
