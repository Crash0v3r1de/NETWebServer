#pragma warning disable CA1416 // The server runs only on Windows and Linux. Without QUIC no such connection exists.
using System.Net.Quic;
using System.Runtime.CompilerServices;
using NETWebServer.Core;
using NETWebServer.Logging;
using NETWebServer.Net;
using NETWebServer.Net.Tls;
using NETWebServer.Platform;
using NETWebServer.Protocols.Http3;

namespace NETWebServer.Http.Server;

/// <summary>
/// One HTTP/3 connection. QUIC does the work that <see cref="Http2Session"/> must do itself: it keeps
/// the streams apart, limits what may be sent and sends lost data again. Each request runs on its own.
/// </summary>
internal sealed class Http3Connection : Connection, ITimeoutHandler
{
    // As for HTTP/2: what costs the client nothing and the server something uses up points, which
    // come back with time and with real work.
    private const int MaxPoints = 1000;
    private const int PointsPerSecond = 100;
    public const int FramePrice = 1;

    /// <summary>For a request that ends early, whoever ended it. That allows 100 at once and 10 each second.</summary>
    public const int ResetPrice = 10;

    /// <summary>How long to wait for the client to learn that it should open no more streams.</summary>
    private const long RetireMs = 1000;

    /// <summary>
    /// How long the client then has to close the connection itself. Closing by the server would drop what the
    /// client has not read yet.
    /// </summary>
    private const long LingerMs = 5000;

    private const long Never = long.MaxValue;

    /// <summary>
    /// Memory for the connection besides what is charged for every connection. Most of it is MsQuic's.
    /// Measured with 500 idle connections on Linux: 58 KB for each, with everything.
    /// </summary>
    private const int BytesPerConnection = 56 * 1024;

    private readonly Lock _gate = new();
    private readonly QuicClient _client;
    private readonly ListenerState _state;
    private readonly TimerNode _timer;
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly int _maxStreams;

    // Work that must end before the connection is given back: requests, and flows that read other streams.
    private int _running;
    private int _otherFlows;
    private int _requests;

    /// <summary>The first request that is not accepted, for the client. Streams of requests have the numbers 0, 4, 8 and so on.</summary>
    private long _nextStream;

    /// <summary>The client was told the last request that counts.</summary>
    private bool _closing;
    private bool _retiring;
    private bool _ended;
    private bool _isShut;

    private long _idleDeadline = Never;
    private long _quietDeadline = Never;
    private long _quietLimit;
    private long _retireDeadline = Never;
    private long _lingerDeadline = Never;

    private QuicStream? _control;
    private Task _controlWrites = Task.CompletedTask;

    // Which of the client's streams that may exist only once were opened.
    private bool _hasControl;
    private bool _hasEncoder;
    private bool _hasDecoder;

    private int _points = MaxPoints;
    private long _pointsAt = Environment.TickCount64;

    public Http3Connection(Http1Endpoint endpoint, QuicClient client)
    {
        Endpoint = endpoint;
        _client = client;
        _state = endpoint.Current;
        _timer = new TimerNode(this);
        _maxStreams = Server.Http3MaxStreams;
    }

    public Http1Endpoint Endpoint { get; }

    /// <summary>Whether nothing can be sent or received any more.</summary>
    public bool IsGone => Volatile.Read(ref _isShut) || Volatile.Read(ref _ended);

    /// <summary>Its requests keep the settings that the connection started with.</summary>
    public override object? SettingsInUse => _state.Settings;

    private ServerSettings Server => _state.Settings.DefaultServer;

    private static long Now => Environment.TickCount64;

    public override void SettingsChanged() => CloseWhenIdle();

    public override void CloseWhenIdle()
    {
        lock (_gate)
        {
            RetireWhenQuiet();
        }
    }

    public override bool CloseIfIdle()
    {
        lock (_gate)
        {
            if (_running > 0)
            {
                return false;
            }

            _closing = true;
        }

        Shut(Http3Error.None);
        return true;
    }

    public override void Abort() => Shut(Http3Error.None);

    protected override async Task RunAsync()
    {
        bool charged = Endpoint.Services.Budget.TryCharge(MemoryUse.Connections, BytesPerConnection);
        try
        {
            if (charged)
            {
                lock (_gate)
                {
                    _idleDeadline = Now + Server.HeaderTimeoutMs;
                    ArmTimer();
                    _controlWrites = OpenControlAsync();
                }

                if (Endpoint.IsClosed || !ReferenceEquals(Endpoint.Current, _state))
                {
                    // The settings changed while the connection was not in the table yet.
                    CloseWhenIdle();
                }

                await AcceptAsync().ConfigureAwait(false);
            }
        }
        catch (Exception e)
        {
            Endpoint.Log.Write(LogLevel.Critical, LogEvent.UnhandledError, "a connection failed because of an error in the server", e);
        }
        finally
        {
            Volatile.Write(ref _ended, true);
            Endpoint.Timers.Remove(_timer);
            Shut(Http3Error.None);
            lock (_gate)
            {
                CheckDrained();
            }

            await _drained.Task.ConfigureAwait(false);
            await IgnoreAsync(_controlWrites).ConfigureAwait(false);
            if (_control is not null)
            {
                await IgnoreAsync(QuicStreams.CloseAsync(_control)).ConfigureAwait(false);
            }

            await IgnoreAsync(_client.Connection.DisposeAsync().AsTask()).ConfigureAwait(false);
            _client.ClientCertificate?.Dispose();
            if (charged)
            {
                Endpoint.Services.Budget.Release(MemoryUse.Connections, BytesPerConnection);
            }
        }
    }

    /// <summary>Whether an exception only says that the client or the connection is gone.</summary>
    public static bool IsNetworkError(Exception e) => e is IOException or ObjectDisposedException or OperationCanceledException;

    private async Task AcceptAsync()
    {
        while (true)
        {
            QuicStream stream;
            try
            {
                stream = await _client.Connection.AcceptInboundStreamAsync().ConfigureAwait(false);
            }
            catch (Exception e) when (IsNetworkError(e) || _isShut)
            {
                LogLoss(e as QuicException);
                return;
            }

            if (stream.Type == QuicStreamType.Unidirectional)
            {
                lock (_gate)
                {
                    _otherFlows++;
                }

                PromptWork.Queue(() => _ = ReadOtherAsync(stream));
            }
            else
            {
                await OnRequestAsync(stream).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Says why a connection ended if it was not the usual end. The access log shows only requests that were cut off.</summary>
    private void LogLoss(QuicException? error)
    {
        // Some clients end a connection in the way of QUIC and not of HTTP/3. For that .NET has only a text.
        if (error is null || IsGone || !Endpoint.Log.IsEnabled(LogLevel.Info)
            || error.ApplicationErrorCode is 0 or (long)Http3Error.None
            || error.Message.Contains("QUIC_STATUS_SUCCESS", StringComparison.Ordinal))
        {
            return;
        }

        long? code = error.ApplicationErrorCode ?? error.TransportErrorCode;
        string number = code is { } value ? $", code 0x{value:x}" : "";
        Endpoint.Log.Write(LogLevel.Info, LogEvent.RequestRejected, $"client {_client.Client}: the HTTP/3 connection was lost: {error.Message} ({error.QuicError}{number})");
    }

    // --- Requests ---

    private async ValueTask OnRequestAsync(QuicStream stream)
    {
        bool accepted;
        int number = 0;
        lock (_gate)
        {
            accepted = !_closing && _running < _maxStreams;
            if (accepted)
            {
                _running++;
                number = ++_requests;
                _nextStream = Math.Max(_nextStream, stream.Id + 4);
                _idleDeadline = Never;
                if (_quietDeadline != Never)
                {
                    _quietDeadline = Math.Min(Now + QuietMoment.Ms, _quietLimit);
                }

                if (Server.KeepAliveTimeoutMs == 0)
                {
                    Retire();
                }
                else if (_requests >= Server.KeepAliveRequests)
                {
                    RetireWhenQuiet();
                }
            }
        }

        if (!accepted)
        {
            // Not even read, so the client can safely repeat it elsewhere.
            stream.Abort(QuicAbortDirection.Both, (long)Http3Error.RequestRejected);
            await IgnoreAsync(QuicStreams.CloseAsync(stream)).ConfigureAwait(false);
            Spend(ResetPrice);
            return;
        }

        Http3Exchange exchange = _state.Http3Exchanges.Rent();
        exchange.Begin(this, _client, stream, number);
        exchange.Head.Begin(Endpoint.Buffers, Server.MaxHeadBytes);
        exchange.Server = Server;
        exchange.Start();
    }

    /// <summary>Runs one request from its first byte to its log entry. It never throws.</summary>
    public async Task RunStreamAsync(Http3Exchange exchange)
    {
        bool isRequest = false;
        try
        {
            isRequest = await exchange.ReceiveHeadAsync().ConfigureAwait(false);
            if (isRequest)
            {
                exchange.Completed = await HandleAsync(exchange).ConfigureAwait(false);
            }
        }
        catch (Exception e)
        {
            // An error here must cost one request, never the server.
            Endpoint.Log.Write(LogLevel.Critical, LogEvent.UnhandledError, "a request failed because of an error in the server", e);
            exchange.Status = exchange.Status == 0 ? 500 : exchange.Status;
        }

        try
        {
            bool isGone = await exchange.CloseAsync().ConfigureAwait(false);
            if (isRequest)
            {
                exchange.Settle(isGone);
                Endpoint.Pipeline.Log(exchange);
                Endpoint.Services.Metrics.Count(exchange);
            }

            Spend(isRequest && exchange.IsComplete ? -1 : ResetPrice);
            exchange.Release();
            if (exchange.IsReusable)
            {
                _state.Http3Exchanges.Return(exchange);
            }
        }
        catch (Exception e)
        {
            Endpoint.Log.Write(LogLevel.Critical, LogEvent.UnhandledError, "a request could not be ended because of an error in the server", e);
        }

        lock (_gate)
        {
            _running--;
            if (_running == 0 && !_closing && !_retiring)
            {
                _idleDeadline = Now + Server.KeepAliveTimeoutMs;
                ArmTimer();
            }

            Linger();
            CheckDrained();
        }
    }

    /// <summary>Once everything is answered and the client was told the last request, the connection ends soon.</summary>
    private void Linger()
    {
        if (_running == 0 && _closing)
        {
            _lingerDeadline = Now + LingerMs;
            ArmTimer();
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> HandleAsync(Http3Exchange exchange)
    {
        if (exchange.RejectStatus != 0)
        {
            exchange.Location = exchange.Server.Root;
            ErrorPages.Set(exchange, exchange.RejectStatus);
            return await exchange.CompleteAsync().ConfigureAwait(false);
        }

        exchange.Server = _state.Settings.FindServer(exchange.Host, exchange);
        if (exchange.IsClientGone)
        {
            // Ended before it began, as in a flood of resets. It is only logged.
            exchange.Location = exchange.Server.Root;
            return false;
        }

        return await Endpoint.Pipeline.RunAsync(exchange).ConfigureAwait(false)
            && (exchange.IsEnded || await exchange.CompleteAsync().ConfigureAwait(false));
    }

    // --- Streams in one direction ---

    /// <summary>Reads a stream that is not for a request, until it ends. It never throws.</summary>
    private async Task ReadOtherAsync(QuicStream stream)
    {
        BufferLease input = default;
        try
        {
            await using (stream.ConfigureAwait(false))
            {
                if (!Endpoint.Buffers.TryRent(BufferSize.Small, out input))
                {
                    Endpoint.Log.Write(LogLevel.Error, LogEvent.ConnectionRefusedMemory, "the memory budget is used up; closing a connection");
                    Shut(Http3Error.ExcessiveLoad);
                    return;
                }

                int length = 0;
                int size;
                long type;
                while ((size = QuicInteger.Read(input.Span[..length], out type)) == 0)
                {
                    int count = await stream.ReadAsync(input.Memory[length..QuicInteger.MaxBytes]).ConfigureAwait(false);
                    if (count == 0)
                    {
                        // It ended before it said what it was for, which is allowed.
                        Spend(ResetPrice);
                        return;
                    }

                    length += count;
                }

                input.Memory[size..length].CopyTo(input.Memory);
                length -= size;
                switch ((Http3StreamType)type)
                {
                    case Http3StreamType.Control when IsFirst(ref _hasControl):
                        await ReadControlAsync(stream, input.Memory, length).ConfigureAwait(false);
                        break;
                    case Http3StreamType.QpackEncoder when IsFirst(ref _hasEncoder):
                        await ReadTableStreamAsync(stream, input.Memory, length, isEncoder: true).ConfigureAwait(false);
                        break;
                    case Http3StreamType.QpackDecoder when IsFirst(ref _hasDecoder):
                        await ReadTableStreamAsync(stream, input.Memory, length, isEncoder: false).ConfigureAwait(false);
                        break;
                    case Http3StreamType.Control or Http3StreamType.QpackEncoder or Http3StreamType.QpackDecoder:
                        Fail(Http3Error.StreamCreation, "a stream that may exist only once was opened again");
                        break;
                    case Http3StreamType.Push:
                        Fail(Http3Error.StreamCreation, "a client cannot push");
                        break;
                    default:
                        // Unknown kinds are allowed, and nobody wants their content.
                        stream.Abort(QuicAbortDirection.Read, (long)Http3Error.StreamCreation);
                        Spend(ResetPrice);
                        break;
                }
            }
        }
        catch (Exception e) when (IsNetworkError(e))
        {
            // The stream was reset, or the connection has ended. Both are noticed elsewhere.
        }
        catch (Exception e)
        {
            Endpoint.Log.Write(LogLevel.Critical, LogEvent.UnhandledError, "a connection failed because of an error in the server", e);
            Shut(Http3Error.Internal);
        }
        finally
        {
            input.Return();
            lock (_gate)
            {
                _otherFlows--;
                CheckDrained();
            }
        }
    }

    private bool IsFirst(ref bool opened)
    {
        lock (_gate)
        {
            bool first = !opened;
            opened = true;
            return first;
        }
    }

    private async ValueTask ReadControlAsync(QuicStream stream, Memory<byte> input, int length)
    {
        bool haveSettings = false;
        long skip = 0;
        int start = 0;
        while (true)
        {
            while (start < length)
            {
                if (skip > 0)
                {
                    int skipped = (int)Math.Min(skip, length - start);
                    skip -= skipped;
                    start += skipped;
                    continue;
                }

                int size = Http3FrameHeader.Read(input.Span[start..length], out Http3FrameHeader frame);
                if (size == 0)
                {
                    break;
                }

                if (!haveSettings && frame.Type != Http3FrameType.Settings)
                {
                    Fail(Http3Error.MissingSettings, "the first frame is not SETTINGS");
                    return;
                }

                bool isWhole = frame.Type is Http3FrameType.Settings or Http3FrameType.GoAway or Http3FrameType.MaxPushId or Http3FrameType.CancelPush;
                if (isWhole && frame.Length > Http3Settings.MaxBytes)
                {
                    Fail(Http3Error.ExcessiveLoad, "a frame on the control stream is too large");
                    return;
                }

                if (isWhole && length - start - size < frame.Length)
                {
                    break;
                }

                start += size;
                if (!isWhole)
                {
                    if (frame.IsReserved || frame.Type is Http3FrameType.Data or Http3FrameType.Headers or Http3FrameType.PushPromise)
                    {
                        Fail(Http3Error.FrameUnexpected, "a frame that does not belong on the control stream");
                        return;
                    }

                    // Priorities are among these. QUIC in .NET has no place for them.
                    skip = frame.Length;
                    Spend(FramePrice + (int)Math.Min(frame.Length >> 10, MaxPoints));
                    continue;
                }

                ReadOnlySpan<byte> payload = input.Span.Slice(start, (int)frame.Length);
                start += payload.Length;
                if (frame.Type == Http3FrameType.Settings)
                {
                    if (haveSettings || !Http3Settings.IsValid(payload))
                    {
                        Fail(haveSettings ? Http3Error.FrameUnexpected : Http3Error.Settings, "a SETTINGS frame is not valid or came again");
                        return;
                    }

                    haveSettings = true;
                    continue;
                }

                Spend(FramePrice);
                if (QuicInteger.Read(payload, out _) != payload.Length || payload.IsEmpty)
                {
                    Fail(Http3Error.Frame, "a frame on the control stream has the wrong size");
                    return;
                }

                if (frame.Type == Http3FrameType.CancelPush)
                {
                    // It must name something that was pushed, and this server never does that.
                    Fail(Http3Error.Id, "a CANCEL_PUSH frame for nothing");
                    return;
                }
            }

            input[start..length].CopyTo(input);
            length -= start;
            start = 0;
            int count = await stream.ReadAsync(input[length..]).ConfigureAwait(false);
            if (count == 0)
            {
                Fail(Http3Error.ClosedCriticalStream, "the control stream was closed");
                return;
            }

            length += count;
        }
    }

    private async ValueTask ReadTableStreamAsync(QuicStream stream, Memory<byte> input, int length, bool isEncoder)
    {
        var check = new QpackStreams();
        while (true)
        {
            if (!(isEncoder ? QpackStreams.IsValidForEncoder(input.Span[..length]) : check.IsValidForDecoder(input.Span[..length])))
            {
                Fail(isEncoder ? Http3Error.QpackEncoderStream : Http3Error.QpackDecoderStream, "the client uses a header table that it was not given");
                return;
            }

            Spend(length >> 4);
            length = await stream.ReadAsync(input).ConfigureAwait(false);
            if (length == 0)
            {
                Fail(Http3Error.ClosedCriticalStream, "a stream for header tables was closed");
                return;
            }
        }
    }

    // --- The server's control stream ---

    private async Task OpenControlAsync()
    {
        // A client that allows no streams keeps this waiting until the time limit for idle connections.
        _control = await _client.Connection.OpenOutboundStreamAsync(QuicStreamType.Unidirectional).ConfigureAwait(false);
        byte[] start = new byte[32];
        int length = Http3Settings.WriteControlStream(start, Server.MaxHeadBytes);
        await _control.WriteAsync(start.AsMemory(0, length)).ConfigureAwait(false);
    }

    /// <summary>Tells the client which requests are not accepted any more: this one and all after it.</summary>
    private void QueueGoAway(long stream)
    {
        _controlWrites = SendAsync(_controlWrites);

        async Task SendAsync(Task before)
        {
            await before.ConfigureAwait(false);
            byte[] frame = new byte[Http3FrameHeader.MaxSize + QuicInteger.MaxBytes];
            int length = new Http3FrameHeader(Http3FrameType.GoAway, QuicInteger.Size(stream)).Write(frame);
            length += QuicInteger.Write(frame.AsSpan(length), stream);
            await _control!.WriteAsync(frame.AsMemory(0, length)).ConfigureAwait(false);
        }
    }

    // --- Closing and time limits ---

    /// <summary>Ends the connection at the next moment in which the client does not seem to start requests.</summary>
    private void RetireWhenQuiet()
    {
        if (!_closing && !_retiring && _quietDeadline == Never)
        {
            _quietLimit = Now + QuietMoment.MaxWaitMs;
            _quietDeadline = Now + QuietMoment.Ms;
            ArmTimer();
        }
    }

    /// <summary>
    /// Ends the connection without losing requests that are on their way: the client is told to open no
    /// more streams, and the last one is named after it had time to read that (RFC 9114, 5.2).
    /// </summary>
    private void Retire()
    {
        if (_closing || _retiring)
        {
            return;
        }

        _retiring = true;
        _idleDeadline = Never;
        _quietDeadline = Never;
        QueueGoAway(QuicInteger.Max - 3);
        _retireDeadline = Now + RetireMs;
        ArmTimer();
    }

    void ITimeoutHandler.OnTimeout()
    {
        bool close = false;
        lock (_gate)
        {
            long now = Now;
            if (_retireDeadline <= now)
            {
                _retireDeadline = Never;
                _closing = true;
                QueueGoAway(_nextStream);
                Linger();
            }
            else if (_idleDeadline <= now || _quietDeadline <= now)
            {
                Retire();
            }
            else
            {
                close = _lingerDeadline <= now;
            }

            ArmTimer();
        }

        if (close)
        {
            Shut(Http3Error.None);
        }
    }

    private void ArmTimer()
    {
        long next = Math.Min(Math.Min(_lingerDeadline, _quietDeadline), Math.Min(_idleDeadline, _retireDeadline));
        if (next != Never && !_ended)
        {
            Endpoint.Timers.Schedule(_timer, Math.Max(next - Now, 0));
        }
    }

    /// <summary>Takes points for something without a purpose, or gives some back.</summary>
    public void Spend(int points)
    {
        bool isFlooded;
        lock (_gate)
        {
            long now = Now;
            long earned = (now - _pointsAt) * PointsPerSecond / 1000;
            if (earned > 0)
            {
                _points = (int)Math.Min(MaxPoints, _points + earned);
                _pointsAt = now;
            }

            _points = Math.Min(_points - points, MaxPoints);
            isFlooded = _points < 0;
        }

        if (isFlooded)
        {
            Fail(Http3Error.ExcessiveLoad, "too much without a purpose");
        }
    }

    /// <summary>Ends the connection because of what the client sent.</summary>
    public void Fail(Http3Error error, string reason)
    {
        if (!IsGone && Endpoint.Log.IsEnabled(LogLevel.Info))
        {
            Endpoint.Log.Write(LogLevel.Info, LogEvent.RequestRejected, $"client {_client.Client} broke the rules of HTTP/3: {reason} ({error})");
        }

        Shut(error);
    }

    /// <summary>Ends the connection now. All its streams fail.</summary>
    private void Shut(Http3Error error)
    {
        lock (_gate)
        {
            if (_isShut)
            {
                return;
            }

            _closing = true;
            Volatile.Write(ref _isShut, true);
        }

        _ = IgnoreAsync(_client.Connection.CloseAsync((long)error).AsTask());
    }

    private void CheckDrained()
    {
        if (_ended && _running == 0 && _otherFlows == 0)
        {
            _drained.TrySetResult();
        }
    }

    public static async Task IgnoreAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception e) when (IsNetworkError(e) || e is InvalidOperationException)
        {
            // What it was about has ended already.
        }
    }
}
