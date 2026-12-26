using System.Runtime.CompilerServices;
using Microsoft.Win32.SafeHandles;
using NETWebServer.Core;
using NETWebServer.Logging;
using NETWebServer.Net;
using NETWebServer.Platform;
using NETWebServer.Net.Tls;
using NETWebServer.Protocols.Http1;
using NETWebServer.Protocols.Http2;
using NETWebServer.Protocols.Preface;

namespace NETWebServer.Http.Server;

/// <summary>
/// Serves the requests of one HTTP/1.x connection, one after another. All reading and writing
/// happens in turns on this one flow; only closing and timeouts come from other threads.
/// </summary>
internal sealed class Http1Connection : Connection, ITimeoutHandler
{
    /// <summary>An unread body up to this size is read and dropped, so that the connection can be kept.</summary>
    private const int MaxDrainBytes = 64 * 1024;

    /// <summary>A body must arrive at this average rate, after the first timeout period. Kestrel uses the same rate.</summary>
    private const int MinBodyBytesPerSecond = 240;

    /// <summary>
    /// Large responses are sent in pieces, because the send timeout covers one piece. This size
    /// and the default 30 seconds allow clients as slow as 35 kbit/s.
    /// </summary>
    private const int MaxSendBytes = 128 * 1024;

    private const long LingerMs = 5000;

    /// <summary>Answered requests that may wait for the output buffer to be sent before they are logged.</summary>
    private const int MaxUnlogged = 16;

    /// <summary>How many requests that were already there may be answered before others get a turn.</summary>
    private const int MaxInTurn = 16;

    private const int Active = 0;
    private const int Idle = 1;
    private const int Closed = 2;

    private readonly Http1Endpoint _endpoint;
    private Transport _transport;
    private readonly TimerNode _timer;
    private int _state = Active;
    private volatile bool _closing;

    // Set by this flow before each request, and read by the search for users of old settings.
    private volatile ListenerState? _current;
    private volatile bool _timedOut;

    // Received bytes that are not used yet are at _start.._end.
    private BufferLease _input;
    private int _start;
    private int _end;

    private BufferLease _output;
    private int _outputLength;
    private long _sendTimeoutMs;
    private ProxyPreface? _preface;

    // Everything the network accepted on this connection, for true byte counts in the log.
    private long _sentTotal;
    private bool _sendFailed;

    // Answered requests that are not logged yet, oldest first. Their heads are still in the input buffer.
    private Http1Exchange? _firstUnlogged;
    private Http1Exchange? _lastUnlogged;
    private int _unlogged;
    private PromptWork? _nextTurn;

    // Set once if the connection turns out to use HTTP/2. From then on it does all the work.
    private volatile Http2Session? _http2;

    public Http1Connection(Http1Endpoint endpoint, Transport transport)
    {
        _endpoint = endpoint;
        _transport = transport;
        _timer = new TimerNode(this);
    }

    /// <summary>What the current request and those not logged yet use. An idle connection looks again before it goes on.</summary>
    public override object? SettingsInUse => _http2 is not null || Volatile.Read(ref _state) == Active ? _current?.Settings : null;

    private bool IsClosing => _closing || _endpoint.IsClosed;

    private ListenerState Current => _current!;

    public override void SettingsChanged()
    {
        if (_http2 is { } session)
        {
            // Its streams keep the settings they started with, and new requests need a new connection.
            session.CloseWhenIdle();
            return;
        }

        if (_endpoint.IsClosed || (_current is { } current && !CanChange(current, _endpoint.Current)))
        {
            CloseWhenIdle();
        }
    }

    public override void CloseWhenIdle()
    {
        _closing = true;
        if (_http2 is { } session)
        {
            session.CloseWhenIdle();
            return;
        }

        CloseIfIdle();
    }

    public override bool CloseIfIdle()
    {
        if (_http2 is { } session)
        {
            return session.CloseIfIdle();
        }

        if (Interlocked.CompareExchange(ref _state, Closed, Idle) != Idle)
        {
            return false;
        }

        _transport.Close();
        return true;
    }

    public override void Abort() => _transport.Abort();

    void ITimeoutHandler.OnTimeout()
    {
        if (!CloseIfIdle())
        {
            _timedOut = true;
            _transport.Abort();
        }
    }

    protected override async Task RunAsync()
    {
        Http1Exchange? exchange = null;
        int requests = 0;
        int inTurn = 0;
        try
        {
            _ = UseCurrentSettings();
            _sendTimeoutMs = Current.Settings.DefaultServer.Root.SendTimeoutMs;
            if (Current.Settings.LoadBalancers is { } trusted && !await ReadPrefaceAsync(trusted).ConfigureAwait(false))
            {
                return;
            }

            if (Current.Tls is { } tls)
            {
                _transport = new TlsTransport(_transport, tls);
            }

            if (!await OpenAsync().ConfigureAwait(false))
            {
                return;
            }

            if (_transport is TlsTransport { IsHttp2: true })
            {
                await ServeHttp2Async().ConfigureAwait(false);
                return;
            }

            while (true)
            {
                bool pipelined = _start < _end;
                if (pipelined)
                {
                    if (_unlogged >= MaxUnlogged)
                    {
                        if (!await FlushAsync().ConfigureAwait(false))
                        {
                            return;
                        }

                        LogAnswered();
                        await (_nextTurn ??= new PromptWork());
                    }
                }
                else
                {
                    // Every request waits here for its flush and its first bytes. Both waits are part of
                    // this method, whose state exists once per connection. Calling FlushAsync and
                    // FillAsync would take a pooled state for each request, and the pool can run empty.
                    int length = _outputLength;
                    if (length > 0)
                    {
                        IoResult flushed = await BeginFlush().ConfigureAwait(false);
                        TimerWheel.Cancel(_timer);
                        if (!CountSent(flushed)
                            || (flushed.Bytes < length && !await SendAsync(_output.Memory[flushed.Bytes..length]).ConfigureAwait(false)))
                        {
                            return;
                        }
                    }

                    LogAnswered();

                    // Hold no memory while waiting for the next request.
                    ReturnBuffers();
                    if (inTurn >= MaxInTurn)
                    {
                        // A fast client has its next request here before this one is finished. It would
                        // keep the processor, and on a busy server others would wait for seconds.
                        inTurn = 0;
                        await (_nextTurn ??= new PromptWork());
                    }

                    if (!BeginIdle(requests))
                    {
                        return;
                    }

                    ValueTask<IoResult> waiting = _transport.WaitForDataAsync();
                    inTurn = waiting.IsCompleted ? inTurn + 1 : 0;
                    IoResult ready = await waiting.ConfigureAwait(false);
                    if (!EndIdle() || !ready.Ok || !PrepareFill())
                    {
                        return;
                    }

                    IoResult received = await _transport.ReceiveAsync(_input.Memory[_end..]).ConfigureAwait(false);
                    if (!Filled(received))
                    {
                        return;
                    }
                }

                if (requests == 0 && Current.Tls is null && Current.Settings.DefaultServer.IsHttp2 && await IsHttp2PrefaceAsync().ConfigureAwait(false))
                {
                    await ServeHttp2Async().ConfigureAwait(false);
                    return;
                }

                if (!UseCurrentSettings())
                {
                    return;
                }

                requests++;
                exchange = Current.Exchanges.Rent();
                exchange.Begin(this, _endpoint.Services, _transport, Id, requests, pipelined, _preface);
                exchange.Server = Current.Settings.DefaultServer;
                ParseStatus status = await ReadHeadAsync(exchange).ConfigureAwait(false);
                if (status == ParseStatus.NeedMore)
                {
                    if (exchange.Parser.Started && _timedOut)
                    {
                        // As in nginx: a client that connects and sends nothing is not worth a log entry.
                        exchange.Status = 408;
                        Answered(ref exchange);
                    }

                    return;
                }

                bool keep = status == ParseStatus.Done
                    ? await ServeAsync(exchange, requests).ConfigureAwait(false)
                    : await RejectAsync(exchange, exchange.Parser.Error).ConfigureAwait(false);
                bool bodyDone = exchange.BodyDone && status == ParseStatus.Done;
                Answered(ref exchange);
                if (!keep)
                {
                    bool flushed = await FlushAsync().ConfigureAwait(false);
                    LogAnswered();
                    if (flushed)
                    {
                        await EndAsync(linger: !(bodyDone && _start == _end)).ConfigureAwait(false);
                    }

                    return;
                }
            }
        }
        catch (Exception e)
        {
            // An error here must cost one connection, never the server.
            _endpoint.Log.Write(LogLevel.Critical, LogEvent.UnhandledError, "a connection failed because of an error in the server", e);
            _transport.Abort();
            if (exchange is not null)
            {
                exchange.Status = exchange.Status == 0 ? 500 : exchange.Status;
                Answered(ref exchange);
            }
        }
        finally
        {
            _endpoint.Timers.Remove(_timer);
            LogAnswered();
            if (exchange is not null)
            {
                ReturnExchange(ref exchange);
            }

            _transport.Dispose();
            ReturnBuffers();
        }
    }

    // --- HTTP/2 ---

    /// <summary>Whether the first bytes are those of an HTTP/2 client. They can never start a valid HTTP/1.x request.</summary>
    private async ValueTask<bool> IsHttp2PrefaceAsync()
    {
        while (true)
        {
            // A method that starts with the same letters, such as PRINT, differs before the target.
            int length = Math.Min(_end - _start, Http2Defaults.Preface.Length);
            if (!_input.Span.Slice(_start, length).SequenceEqual(Http2Defaults.Preface[..length]))
            {
                return false;
            }

            if (length == Http2Defaults.Preface.Length)
            {
                return true;
            }

            _endpoint.Timers.Schedule(_timer, Current.Settings.DefaultServer.HeaderTimeoutMs);
            bool received = await FillAsync().ConfigureAwait(false);
            if (!TimerWheel.Cancel(_timer) || !received)
            {
                return false;
            }
        }
    }

    private async ValueTask ServeHttp2Async()
    {
        while (_end - _start < Http2Defaults.Preface.Length)
        {
            // Only after TLS: without it the preface was how HTTP/2 was recognised.
            _endpoint.Timers.Schedule(_timer, Current.Settings.DefaultServer.HeaderTimeoutMs);
            bool received = await FillAsync().ConfigureAwait(false);
            if (!TimerWheel.Cancel(_timer) || !received)
            {
                return;
            }
        }

        if (!_input.Span[_start.._end].StartsWith(Http2Defaults.Preface))
        {
            _endpoint.Log.Write(LogLevel.Info, LogEvent.RequestRejected, $"client {_transport.Client} chose HTTP/2 and did not begin with its preface");
            return;
        }

        var session = new Http2Session(_endpoint, Current, _transport, Id, _preface);
        _http2 = session;
        Interlocked.MemoryBarrier();
        if (IsClosing || !ReferenceEquals(_endpoint.Current, Current))
        {
            // The settings changed while nobody could tell the session.
            session.CloseWhenIdle();
        }

        BufferLease input = _input;
        _input = default;
        await session.RunAsync(input, _start + Http2Defaults.Preface.Length, _end).ConfigureAwait(false);
    }

    // --- Settings ---

    /// <summary>
    /// Changes to the newest settings. Requests that are not logged yet still need the old ones,
    /// so it waits for them; there are never more than a few.
    /// Returns false if the connection must end without another answer.
    /// </summary>
    private bool UseCurrentSettings()
    {
        ListenerState next = _endpoint.Current;
        if (ReferenceEquals(next, _current) || _unlogged > 0)
        {
            return true;
        }

        if (_current is { } current && !CanChange(current, next))
        {
            // Answer this request as the client expects, and then end.
            _closing = true;
            return true;
        }

        bool isNew = _current is null;
        while (true)
        {
            // Announce first and look again after. Whoever frees old settings does the reverse, so
            // either it sees this connection or this connection sees the newer settings.
            _current = next;
            Interlocked.MemoryBarrier();
            ListenerState newest = _endpoint.Current;
            if (ReferenceEquals(newest, next))
            {
                return true;
            }

            if (!isNew && !CanChange(next, newest))
            {
                return false;
            }

            next = newest;
        }
    }

    /// <summary>A connection cannot begin or stop using TLS or the PROXY protocol half way.</summary>
    private static bool CanChange(ListenerState from, ListenerState to) =>
        (from.Tls is null) == (to.Tls is null) && (from.Settings.LoadBalancers is null) == (to.Settings.LoadBalancers is null);

    // --- Requests ---

    /// <summary>Reads until the head is complete or refused. <see cref="ParseStatus.NeedMore"/> means the client is gone or too slow.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ParseStatus> ReadHeadAsync(Http1Exchange exchange)
    {
        ServerSettings server = exchange.Server;
        bool timed = false;
        while (true)
        {
            ParseStatus status = exchange.Parse(_input, _start, _end - _start, server.MaxHeadBytes);
            if (status != ParseStatus.NeedMore)
            {
                if (timed)
                {
                    TimerWheel.Cancel(_timer);
                }

                _start += exchange.Parser.Consumed;
                return status;
            }

            if (!timed)
            {
                // One deadline for the whole head. Sending single bytes does not move it.
                timed = true;
                _endpoint.Timers.Schedule(_timer, server.HeaderTimeoutMs);

                // Answers to earlier pipelined requests must not wait for this one.
                if (_outputLength > 0 && !await FlushKeepingTimerAsync(server.HeaderTimeoutMs).ConfigureAwait(false))
                {
                    return ParseStatus.NeedMore;
                }

                // Making room may overwrite the heads of the requests before this one.
                LogAnswered();
            }

            if (!MakeRoom(exchange) || !await FillAsync().ConfigureAwait(false))
            {
                return ParseStatus.NeedMore;
            }
        }
    }

    /// <summary>Handles one accepted request. Returns whether the connection can be used again.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> ServeAsync(Http1Exchange exchange, int requests)
    {
        exchange.HeadDone();
        exchange.Server = Current.Settings.FindServer(exchange.Host, exchange);
        exchange.KeepAlive = exchange.Parser.KeepAlive
            && requests < exchange.Server.KeepAliveRequests
            && exchange.Server.KeepAliveTimeoutMs > 0
            && !IsClosing;

        if (exchange.Parser.TargetIsHttps && !exchange.IsSecure)
        {
            return await RejectAsync(exchange, Http1Error.InvalidTarget).ConfigureAwait(false);
        }

        // If this fails the response is cut short. Only closing the connection tells the client.
        bool sent = await _endpoint.Pipeline.RunAsync(exchange).ConfigureAwait(false)
            && (exchange.IsEnded || await CompleteResponseAsync(exchange).ConfigureAwait(false));
        exchange.Completed = sent;
        if (!sent)
        {
            _transport.Abort();
            return false;
        }

        if (exchange.KeepAlive && !exchange.BodyDone)
        {
            exchange.KeepAlive = await DrainBodyAsync(exchange).ConfigureAwait(false);
        }

        return exchange.KeepAlive;
    }

    /// <summary>Answers a request that broke the protocol. The connection is closed afterwards.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> RejectAsync(Http1Exchange exchange, Http1Error error)
    {
        if (_endpoint.Log.IsEnabled(LogLevel.Info))
        {
            _endpoint.Log.Write(LogLevel.Info, LogEvent.RequestRejected, $"client {_transport.Client} sent an invalid request: {error}");
        }

        exchange.KeepAlive = false;
        exchange.Location = exchange.Server.Root;
        exchange.MethodKnown();
        ErrorPages.Set(exchange, error.StatusCode());
        exchange.Completed = await CompleteResponseAsync(exchange).ConfigureAwait(false);
        return false;
    }

    /// <summary>
    /// Puts a finished request in line for the log. It is logged once its response has been handed
    /// to the network, because only then is it known how much of it was accepted.
    /// </summary>
    private void Answered(ref Http1Exchange? exchange)
    {
        if (_lastUnlogged is null)
        {
            _firstUnlogged = exchange;
        }
        else
        {
            _lastUnlogged.NextAnswered = exchange;
        }

        _lastUnlogged = exchange;
        _unlogged++;
        exchange = null;
    }

    /// <summary>Logs the requests in line. Call it when the output buffer has been sent or has failed.</summary>
    private void LogAnswered()
    {
        while (_firstUnlogged is { } exchange)
        {
            _firstUnlogged = exchange.NextAnswered;
            exchange.NextAnswered = null;
            exchange.Settle(_sentTotal, _sendFailed);
            _endpoint.Pipeline.Log(exchange);
            _endpoint.Services.Metrics.Count(exchange);
            ReturnExchange(ref exchange!);
        }

        _lastUnlogged = null;
        _unlogged = 0;
    }

    /// <summary>Adds up what the network accepted. Returns false if the connection is broken.</summary>
    private bool CountSent(IoResult result)
    {
        // A failed operation may have sent a part first.
        _sentTotal += Math.Max(result.Bytes, 0);
        if (result.Ok && result.Bytes > 0)
        {
            return true;
        }

        _sendFailed = true;
        return false;
    }

    private void ReturnExchange(ref Http1Exchange? exchange)
    {
        exchange!.HeadLease.Return();
        exchange.HeadLease = default;
        exchange.Release();
        Current.Exchanges.Return(exchange);
        exchange = null;
    }

    // --- Request body ---

    internal ValueTask<int> ReadBodyAsync(Http1Exchange exchange, Memory<byte> buffer)
    {
        if (buffer.IsEmpty)
        {
            throw new ArgumentException("The buffer is empty.", nameof(buffer));
        }

        return exchange.BodyDone ? new ValueTask<int>(0) : ReadBodySlowAsync(exchange, buffer);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<int> ReadBodySlowAsync(Http1Exchange exchange, Memory<byte> buffer)
    {
        if (exchange.OwesContinue)
        {
            exchange.OwesContinue = false;
            if (_start == _end && !exchange.HasStarted)
            {
                if (!await ReserveOutputAsync(25).ConfigureAwait(false))
                {
                    throw ClientGone();
                }

                Queue("HTTP/1.1 100 Continue\r\n\r\n"u8);
                if (!await FlushAsync().ConfigureAwait(false))
                {
                    throw ClientGone();
                }
            }
        }

        return exchange.Parser.IsChunked
            ? await ReadChunkedAsync(exchange, buffer).ConfigureAwait(false)
            : await ReadKnownLengthAsync(exchange, buffer).ConfigureAwait(false);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<int> ReadKnownLengthAsync(Http1Exchange exchange, Memory<byte> buffer)
    {
        // Never read past the end of this body: what follows is the next request.
        int wanted = (int)Math.Min(buffer.Length, exchange.BodyRemaining);
        int count = Math.Min(wanted, _end - _start);
        if (count > 0)
        {
            _input.Memory.Slice(_start, count).CopyTo(buffer);
            _start += count;
        }
        else
        {
            count = await ReceiveBodyAsync(exchange, buffer[..wanted]).ConfigureAwait(false);
        }

        exchange.BodyReceived += count;
        exchange.BodyRemaining -= count;
        exchange.BodyDone = exchange.BodyRemaining == 0;
        return count;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<int> ReadChunkedAsync(Http1Exchange exchange, Memory<byte> buffer)
    {
        while (true)
        {
            // Looking at no more than the buffer can hold means that any data found will fit.
            ReadOnlyMemory<byte> available = _input.Memory.Slice(_start, Math.Min(_end - _start, buffer.Length));
            ChunkStatus status = exchange.Chunks.Read(available.Span, out int consumed, out Range data);
            _start += consumed;
            exchange.BodyFraming += consumed - (status == ChunkStatus.Data ? data.End.Value - data.Start.Value : 0);
            switch (status)
            {
                case ChunkStatus.Data:
                    ReadOnlyMemory<byte> found = available[data];
                    exchange.BodyReceived += found.Length;
                    if (exchange.BodyReceived > exchange.Location.MaxBodyBytes)
                    {
                        throw new HttpFailure(413, "the request body is too large");
                    }

                    found.CopyTo(buffer);
                    return found.Length;

                case ChunkStatus.Done:
                    exchange.BodyDone = true;
                    return 0;

                case ChunkStatus.Error:
                    // Where the next request starts is unknown now, so the connection must not be kept.
                    exchange.KeepAlive = false;
                    throw new HttpFailure(400, $"invalid chunked body: {exchange.Chunks.Error}");
            }

            if (_start == _end)
            {
                MoveInputAwayFromHead(exchange);
                _end = await ReceiveBodyAsync(exchange, _input.Memory).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Starts a new input buffer, because the old one holds the head, which is needed until the end.</summary>
    private void MoveInputAwayFromHead(Http1Exchange exchange)
    {
        if (exchange.HeadLease.IsEmpty)
        {
            if (!_endpoint.Buffers.TryRent(BufferSize.Medium, out BufferLease lease))
            {
                throw new HttpFailure(503, "the memory budget is used up");
            }

            exchange.HeadLease = _input;
            _input = lease;
        }

        _start = 0;
        _end = 0;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<int> ReceiveBodyAsync(Http1Exchange exchange, Memory<byte> buffer)
    {
        if (exchange.BodyStartedAt == 0)
        {
            exchange.BodyStartedAt = Environment.TickCount64;

            // The client may wait for answers to earlier requests before it sends this body.
            if (!await FlushAsync().ConfigureAwait(false))
            {
                exchange.KeepAlive = false;
                throw ClientGone();
            }
        }

        ValueTask<IoResult> pending = _transport.ReceiveAsync(buffer);
        IoResult result;
        if (pending.IsCompleted)
        {
            result = await pending.ConfigureAwait(false);
        }
        else
        {
            // Two limits: the wait for the next bytes, and an average rate for the whole body.
            // Without the second, one byte every few seconds would keep the request open for days.
            long timeout = exchange.Location.BodyTimeoutMs;
            long elapsed = Environment.TickCount64 - exchange.BodyStartedAt;
            long allowed = timeout + exchange.BodyReceived * 1000 / MinBodyBytesPerSecond - elapsed;
            _endpoint.Timers.Schedule(_timer, Math.Clamp(allowed, 0, timeout));
            result = await pending.ConfigureAwait(false);
            TimerWheel.Cancel(_timer);
        }

        if (result.Bytes > 0 && result.Ok)
        {
            return result.Bytes;
        }

        exchange.KeepAlive = false;
        throw _timedOut ? new HttpFailure(408, "the request body arrived too slowly") : ClientGone();
    }

    /// <summary>Reads and drops the rest of a small body. Returns whether the next request can be read.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> DrainBodyAsync(Http1Exchange exchange)
    {
        if (exchange.OwesContinue || exchange.BodyRemaining > MaxDrainBytes || !_endpoint.Buffers.TryRent(BufferSize.Medium, out BufferLease lease))
        {
            return false;
        }

        try
        {
            // The client may wait for the response before it sends the rest.
            if (!await FlushAsync().ConfigureAwait(false))
            {
                return false;
            }

            int total = 0;
            while (total <= MaxDrainBytes)
            {
                int count = await ReadBodyAsync(exchange, lease.Memory).ConfigureAwait(false);
                if (count == 0)
                {
                    return true;
                }

                total += count;
            }

            return exchange.BodyDone;
        }
        catch (HttpFailure)
        {
            return false;
        }
        finally
        {
            lease.Return();
        }
    }

    // --- Response ---

    /// <summary>Sends what the handlers left to send. Returns false if the response could not be completed.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> CompleteResponseAsync(Http1Exchange exchange)
    {
        if (exchange.HasStarted)
        {
            if (exchange.Encoder is not null && exchange.ResponseHasBody)
            {
                return await SendEncodedAsync(exchange, default).ConfigureAwait(false);
            }

            if (exchange.ChunkedResponse)
            {
                if (!await ReserveOutputAsync(5).ConfigureAwait(false))
                {
                    return false;
                }

                Queue("0\r\n\r\n"u8);
                exchange.CountQueued(0, 0, framing: 5);
                return true;
            }

            // A short body must not look complete.
            return !exchange.ResponseHasBody || exchange.ContentLength is null || exchange.BodyBytesQueued == exchange.ContentLength;
        }

        exchange.PrepareHead();
        ReadOnlyMemory<byte> body = exchange.Body;
        if (exchange.Encoder is not null && exchange.ResponseHasBody)
        {
            return await SendEncodedAsync(exchange, body).ConfigureAwait(false);
        }

        if (!exchange.IsLengthUnknown)
        {
            exchange.ContentLength ??= body.Length;
        }

        if (!await WriteHeadAsync(exchange).ConfigureAwait(false))
        {
            return false;
        }

        if (!exchange.ResponseHasBody)
        {
            return true;
        }

        if (body.IsEmpty || exchange.ContentLength != body.Length)
        {
            // A handler that promised a body and did not send it must not leave the client waiting.
            return exchange.ContentLength == 0;
        }

        exchange.CountQueued(0, body.Length);
        return await SendOrQueueAsync(body).ConfigureAwait(false);
    }

    /// <summary>Completes the response while its handler is still at work.</summary>
    internal async ValueTask EndAsync(Http1Exchange exchange)
    {
        bool sent = await CompleteResponseAsync(exchange).ConfigureAwait(false);
        if (!sent)
        {
            throw ClientGone();
        }

        exchange.IsEnded = true;
        if (!await FlushAsync().ConfigureAwait(false))
        {
            throw ClientGone();
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> SendEncodedAsync(Http1Exchange exchange, ReadOnlyMemory<byte> body)
    {
        try
        {
            await exchange.FinishBodyAsync(body).ConfigureAwait(false);
        }
        catch (HttpFailure)
        {
            return false;
        }

        exchange.Encoder!.Dispose();
        exchange.Encoder = null;
        return exchange.HasStarted && await CompleteResponseAsync(exchange).ConfigureAwait(false);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask WriteAsync(Http1Exchange exchange, ReadOnlyMemory<byte> data)
    {
        if (!exchange.HasStarted)
        {
            if (exchange.Status == 0)
            {
                exchange.Status = 200;
            }

            if (!await WriteHeadAsync(exchange).ConfigureAwait(false))
            {
                throw ClientGone();
            }
        }

        if (exchange.ResponseHasBody && !data.IsEmpty)
        {
            if (exchange.ContentLength is { } declared && exchange.BodyBytesQueued + data.Length > declared)
            {
                throw new InvalidOperationException("The response body is longer than its declared length.");
            }

            int framing = 0;
            if (exchange.ChunkedResponse)
            {
                if (!await ReserveOutputAsync(20).ConfigureAwait(false))
                {
                    throw ClientGone();
                }

                framing = QueueChunkSize(data.Length) + 2;
            }

            exchange.CountQueued(0, data.Length, framing);
            if (!await SendOrQueueAsync(data).ConfigureAwait(false))
            {
                throw ClientGone();
            }

            if (exchange.ChunkedResponse)
            {
                if (!await ReserveOutputAsync(2).ConfigureAwait(false))
                {
                    throw ClientGone();
                }

                Queue("\r\n"u8);
            }
        }

        // A handler that writes in pieces wants each piece to arrive.
        if (!await FlushAsync().ConfigureAwait(false))
        {
            throw ClientGone();
        }
    }

    internal bool SendsFiles => _transport.SendsFiles;

    /// <summary>Sends the head, if it is still waiting, and as much of the file as fits now.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<int> SendFileAsync(Http1Exchange exchange, SafeFileHandle file, long position, int count)
    {
        if (!exchange.HasStarted && !await WriteHeadAsync(exchange).ConfigureAwait(false))
        {
            throw ClientGone();
        }

        if (exchange.ContentLength is not { } declared || exchange.BodyBytesQueued + count > declared)
        {
            throw new InvalidOperationException("The response body is longer than its declared length.");
        }

        IoResult result = _transport.SendFile(_output.Span[.._outputLength], file, position, count);
        if (!result.Ok)
        {
            CountSent(result);
            throw ClientGone();
        }

        if (result.Bytes == 0)
        {
            return 0;
        }

        // Counts what was sent, so it comes after the counts of what was given to send.
        int head = Math.Min(result.Bytes, _outputLength);
        int body = result.Bytes - head;
        exchange.CountQueued(0, body);
        CountSent(result);
        _output.Span[head.._outputLength].CopyTo(_output.Span);
        _outputLength -= head;
        return body;
    }

    private ValueTask<bool> WriteHeadAsync(Http1Exchange exchange)
    {
        DecideFraming(exchange);
        int needed = StatusLine.MaxLength + exchange.ResponseHeaders.Length + exchange.ContentType.Length + 256;
        if (TryReserveOutput(needed))
        {
            QueueHead(exchange);
            return new ValueTask<bool>(true);
        }

        return FlushThenWriteHeadAsync(exchange, needed);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> FlushThenWriteHeadAsync(Http1Exchange exchange, int needed)
    {
        if (!await ReserveOutputAsync(needed).ConfigureAwait(false))
        {
            return false;
        }

        QueueHead(exchange);
        return true;
    }

    private void DecideFraming(Http1Exchange exchange)
    {
        // The client is still waiting to send a body that nobody asked for, or has more of it
        // than is worth reading. The connection cannot be used again.
        if (!exchange.BodyDone && (exchange.OwesContinue || exchange.BodyRemaining > MaxDrainBytes))
        {
            exchange.KeepAlive = false;
        }

        if (IsClosing)
        {
            exchange.KeepAlive = false;
        }

        if (exchange.ResponseHasBody && exchange.ContentLength is null)
        {
            // HTTP/1.0 clients do not know chunks. Closing marks the end of the body.
            exchange.ChunkedResponse = exchange.Parser.MinorVersion == 1;
            exchange.KeepAlive &= exchange.ChunkedResponse;
        }
    }

    private void QueueHead(Http1Exchange exchange)
    {
        exchange.ResponseStart = _sentTotal + _outputLength;
        var writer = new ByteWriter(_output.Span[_outputLength..]);
        Span<byte> line = stackalloc byte[StatusLine.MaxLength];
        writer.Append(line[..StatusLine.Write(line, exchange.Status)]);
        LocationSettings location = exchange.Location ?? exchange.Server.Root;
        _sendTimeoutMs = location.SendTimeoutMs;
        ServerTokens tokens = location.ServerTokens;
        if (tokens != ServerTokens.None)
        {
            writer.Append(tokens == ServerTokens.On ? _endpoint.ServerHeader : "Server: NETWebServer\r\n"u8);
        }

        if (exchange.Date is { } made)
        {
            Span<byte> date = stackalloc byte[HttpDate.Length];
            HttpDate.Write(date, made);
            writer.Append("Date: "u8);
            writer.Append(date);
            writer.Append("\r\n"u8);
        }
        else
        {
            writer.Append(_endpoint.Date.Bytes);
        }

        if (!exchange.ContentType.IsEmpty)
        {
            writer.Append("Content-Type: "u8);
            writer.Append(exchange.ContentType.Span);
            writer.Append("\r\n"u8);
        }

        if (exchange.ChunkedResponse)
        {
            writer.Append("Transfer-Encoding: chunked\r\n"u8);
        }
        else if (exchange.ContentLength is { } length && exchange.Status is not (204 or 304))
        {
            writer.Append("Content-Length: "u8);
            writer.Append(length);
            writer.Append("\r\n"u8);
        }

        if (exchange.IsUpgrade)
        {
            writer.Append("Connection: upgrade\r\n"u8);
        }
        else if (!exchange.KeepAlive)
        {
            writer.Append("Connection: close\r\n"u8);
        }
        else if (exchange.Parser.MinorVersion == 0)
        {
            writer.Append("Connection: keep-alive\r\n"u8);
        }

        writer.Append(exchange.ResponseHeaders);
        writer.Append("\r\n"u8);
        if (writer.Truncated)
        {
            // Never send a head that was cut off: the rest of the stream would be misread.
            throw new InvalidOperationException("The response head does not fit its buffer.");
        }

        _outputLength += writer.Length;
        exchange.MarkStarted();
        exchange.CountQueued(writer.Length, 0);
    }

    // --- Output buffer ---

    private void Queue(ReadOnlySpan<byte> bytes)
    {
        bytes.CopyTo(_output.Span[_outputLength..]);
        _outputLength += bytes.Length;
    }

    private int QueueChunkSize(int size)
    {
        var writer = new ByteWriter(_output.Span[_outputLength..]);
        writer.AppendFormatted(size, "x");
        writer.Append("\r\n"u8);
        _outputLength += writer.Length;
        return writer.Length;
    }

    private bool TryReserveOutput(int bytes)
    {
        if (_output.IsEmpty)
        {
            BufferSize size = bytes <= BufferPool.SmallBytes ? BufferSize.Small
                : bytes <= BufferPool.MediumBytes ? BufferSize.Medium
                : BufferSize.Large;
            return _endpoint.Buffers.TryRent(size, out _output) && bytes <= _output.Length;
        }

        return bytes <= _output.Length - _outputLength;
    }

    /// <summary>Makes room in the output buffer. Returns false if the client is gone or memory is used up.</summary>
    private ValueTask<bool> ReserveOutputAsync(int bytes) =>
        TryReserveOutput(bytes) ? new ValueTask<bool>(true) : FlushThenReserveAsync(bytes);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> FlushThenReserveAsync(int bytes)
    {
        if (!await FlushAsync().ConfigureAwait(false))
        {
            return false;
        }

        if (TryReserveOutput(bytes))
        {
            return true;
        }

        // Empty but too small: take a larger one.
        _output.Return();
        _output = default;
        return TryReserveOutput(bytes);
    }

    /// <summary>Small data joins the output buffer; large data is sent from where it is, without copying.</summary>
    private ValueTask<bool> SendOrQueueAsync(ReadOnlyMemory<byte> data)
    {
        if (TryReserveOutput(data.Length))
        {
            Queue(data.Span);
            return new ValueTask<bool>(true);
        }

        return FlushThenSendAsync(data);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> FlushThenSendAsync(ReadOnlyMemory<byte> data)
    {
        // Filling the buffer first lets the head and the start of the body share a packet.
        int fill = _output.IsEmpty ? 0 : _output.Length - _outputLength;
        if (fill > 0)
        {
            Queue(data.Span[..fill]);
            data = data[fill..];
        }

        return await FlushAsync().ConfigureAwait(false) && await SendAsync(data).ConfigureAwait(false);
    }

    private ValueTask<bool> FlushAsync()
    {
        if (_outputLength == 0)
        {
            return new ValueTask<bool>(true);
        }

        int length = _outputLength;
        _outputLength = 0;
        return SendAsync(_output.Memory[..length]);
    }

    /// <summary>Starts sending the output buffer. The caller stops the timer and handles a partial send.</summary>
    private ValueTask<IoResult> BeginFlush()
    {
        ValueTask<IoResult> pending = _transport.SendAsync(_output.Memory[.._outputLength]);
        _outputLength = 0;
        if (!pending.IsCompleted)
        {
            _endpoint.Timers.Schedule(_timer, _sendTimeoutMs);
        }

        return pending;
    }

    /// <summary>Flushes while the head timer is running. Sending uses the same timer, so it is set again after.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> FlushKeepingTimerAsync(long headerTimeoutMs)
    {
        bool sent = await FlushAsync().ConfigureAwait(false);
        _endpoint.Timers.Schedule(_timer, headerTimeoutMs);
        return sent;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> SendAsync(ReadOnlyMemory<byte> data)
    {
        while (!data.IsEmpty)
        {
            ValueTask<IoResult> pending = _transport.SendAsync(data[..Math.Min(data.Length, MaxSendBytes)]);
            IoResult result;
            if (pending.IsCompleted)
            {
                result = await pending.ConfigureAwait(false);
            }
            else
            {
                _endpoint.Timers.Schedule(_timer, _sendTimeoutMs);
                result = await pending.ConfigureAwait(false);
                TimerWheel.Cancel(_timer);
            }

            if (!CountSent(result))
            {
                return false;
            }

            data = data[result.Bytes..];
        }

        return true;
    }

    // --- Input buffer ---

    /// <summary>Receives into the free part of the input buffer. Returns false if the client closed or failed.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> FillAsync() =>
        PrepareFill() && Filled(await _transport.ReceiveAsync(_input.Memory[_end..]).ConfigureAwait(false));

    private bool PrepareFill()
    {
        if (_input.IsEmpty && !_endpoint.Buffers.TryRent(BufferSize.Small, out _input))
        {
            _endpoint.Log.Write(LogLevel.Error, LogEvent.ConnectionRefusedMemory, "the memory budget is used up; closing a connection");
            return false;
        }

        return true;
    }

    private bool Filled(IoResult result)
    {
        if (!result.Ok || result.Bytes == 0)
        {
            return false;
        }

        _end += result.Bytes;
        return true;
    }

    /// <summary>
    /// Makes sure there is space to receive more of a head. It can move the head to another buffer,
    /// so the exchange is told at once: the old buffer may soon hold another client's request.
    /// </summary>
    private bool MakeRoom(Http1Exchange exchange)
    {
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
            if (_input.Length == BufferPool.LargeBytes || !_endpoint.Buffers.TryRent(next, out BufferLease larger))
            {
                return false;
            }

            _input.Memory[.._end].CopyTo(larger.Memory);
            _input.Return();
            _input = larger;
        }

        _start = 0;
        _end = length;
        exchange.HeadMoved(_input, 0, _end);
        return true;
    }

    private void ReturnBuffers()
    {
        _input.Return();
        _input = default;
        _start = 0;
        _end = 0;
        _output.Return();
        _output = default;
        _outputLength = 0;
    }

    // --- Load balancers and other protocols ---

    /// <summary>Whether the client has certainly closed the connection. Data that arrived first hides it.</summary>
    internal bool IsClientGone => _transport.IsReadable(out bool ended) && ended;

    /// <summary>Reads the header that a load balancer sends first. Returns false if the connection must be closed.</summary>
    private async ValueTask<bool> ReadPrefaceAsync(IReadOnlyList<AddressRange> trusted)
    {
        if (!RealIpSettings.Contains(trusted, _transport.Client))
        {
            _endpoint.Log.Write(LogLevel.Info, LogEvent.RequestRejected, $"client {_transport.Client} is not a load balancer named by \"set_real_ip_from\", and only those may connect here");
            return false;
        }

        _endpoint.Timers.Schedule(_timer, Current.Settings.DefaultServer.HeaderTimeoutMs);
        while (true)
        {
            if (!await FillAsync().ConfigureAwait(false))
            {
                return false;
            }

            ProxyHeaderStatus status = ProxyHeader.Parse(_input.Span[.._end], out int consumed, out ProxyEnd source, out ProxyEnd destination);
            if (status == ProxyHeaderStatus.NeedMore)
            {
                continue;
            }

            if (status == ProxyHeaderStatus.Error || !TimerWheel.Cancel(_timer))
            {
                _endpoint.Log.Write(LogLevel.Info, LogEvent.RequestRejected, $"load balancer {_transport.Client} did not send a valid header of the PROXY protocol");
                return false;
            }

            _preface = status == ProxyHeaderStatus.Local ? null
                : new ProxyPreface(ClientAddress.From(source.Address, source.Port), ClientAddress.From(destination.Address, destination.Port));
            if (consumed < _end)
            {
                _transport = new PrefacedTransport(_transport, _input.Span[consumed.._end].ToArray());
            }

            ReturnBuffers();
            return true;
        }
    }

    /// <summary>Sends the head of a 101 response and gives the connection to a handler.</summary>
    internal async ValueTask<IClientTunnel> UpgradeAsync(Http1Exchange exchange)
    {
        exchange.Status = 101;
        exchange.PrepareHead();
        if (!await WriteHeadAsync(exchange).ConfigureAwait(false) || !await FlushAsync().ConfigureAwait(false))
        {
            throw ClientGone();
        }

        // Such a connection may stay open for hours. Only the request head is needed until the end, for the log.
        _output.Return();
        _output = default;
        _transport.AllowBothDirections();
        return new Tunnel(this, exchange);
    }

    /// <summary>The time limits are the handler's own from here on.</summary>
    private sealed class Tunnel(Http1Connection connection, Http1Exchange exchange) : IClientTunnel
    {
        public ValueTask<IoResult> WaitForDataAsync() =>
            connection._start < connection._end ? new(new IoResult(0, System.Net.Sockets.SocketError.Success)) : connection._transport.WaitForDataAsync();

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        public async ValueTask<IoResult> ReceiveAsync(Memory<byte> buffer)
        {
            IoResult result;
            if (connection._start < connection._end)
            {
                // What arrived together with the request.
                int count = Math.Min(buffer.Length, connection._end - connection._start);
                connection._input.Memory.Slice(connection._start, count).CopyTo(buffer);
                connection._start += count;
                result = new IoResult(count, System.Net.Sockets.SocketError.Success);
            }
            else
            {
                result = await connection._transport.ReceiveAsync(buffer).ConfigureAwait(false);
            }

            exchange.BodyReceived += Math.Max(result.Bytes, 0);
            return result;
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        public async ValueTask<bool> SendAsync(ReadOnlyMemory<byte> data)
        {
            exchange.CountQueued(0, data.Length);
            while (!data.IsEmpty)
            {
                IoResult result = await connection._transport.SendAsync(data).ConfigureAwait(false);
                if (!connection.CountSent(result))
                {
                    return false;
                }

                data = data[result.Bytes..];
            }

            return true;
        }

        public ValueTask ShutdownSendAsync() => connection._transport.ShutdownSendAsync();

        public void Close() => connection._transport.Close();
    }

    // --- Waiting and closing ---

    private bool BeginIdle(int requests)
    {
        ServerSettings server = Current.Settings.DefaultServer;
        _endpoint.Timers.Schedule(_timer, requests == 0 ? server.HeaderTimeoutMs : server.KeepAliveTimeoutMs);
        if (Interlocked.CompareExchange(ref _state, Idle, Active) != Active)
        {
            return false;
        }

        // CloseWhenIdle sets the flag first and then looks at the state; this does the reverse, so
        // a request to close is never missed.
        return !IsClosing || !CloseIfIdle();
    }

    private bool EndIdle()
    {
        // When the timeout has already fired, its handler may still be about to run. It must not
        // find a request in progress, so the connection ends here.
        bool inTime = TimerWheel.Cancel(_timer);
        return Interlocked.CompareExchange(ref _state, Active, Idle) == Idle && inTime;
    }

    /// <summary>Gets the connection ready, which for TLS is the handshake.</summary>
    private ValueTask<bool> OpenAsync()
    {
        ValueTask<OpenResult> open = _transport.OpenAsync();
        return open.IsCompletedSuccessfully && Current.Tls is null ? new ValueTask<bool>(open.Result.Ok) : WaitAsync(open);

        async ValueTask<bool> WaitAsync(ValueTask<OpenResult> pending)
        {
            _endpoint.Timers.Schedule(_timer, Current.Settings.DefaultServer.HeaderTimeoutMs);
            OpenResult result = await pending.ConfigureAwait(false);
            bool inTime = TimerWheel.Cancel(_timer);
            _endpoint.Services.Metrics.CountHandshake(result.Ok);
            if (!result.Ok && result.Problem is not null && _endpoint.Log.IsEnabled(LogLevel.Info))
            {
                _endpoint.Log.Write(LogLevel.Info, LogEvent.HandshakeFailed,
                    $"client {_transport.Client}: the TLS handshake failed: {(_timedOut ? "it took too long" : result.Problem)}");
            }

            return result.Ok && inTime;
        }
    }

    /// <summary>
    /// Ends the connection in good order. With <paramref name="linger"/> it waits for the client to
    /// finish first: closing with unread data would reset the connection, and the client could lose
    /// the response that explains the problem.
    /// </summary>
    private async Task EndAsync(bool linger)
    {
        _endpoint.Timers.Schedule(_timer, LingerMs);
        await _transport.ShutdownSendAsync().ConfigureAwait(false);
        if (!linger)
        {
            return;
        }

        if (_input.IsEmpty && !_endpoint.Buffers.TryRent(BufferSize.Small, out _input))
        {
            return;
        }

        IoResult result;
        do
        {
            result = await _transport.ReceiveAsync(_input.Memory).ConfigureAwait(false);
        }
        while (result.Ok && result.Bytes > 0);
    }

    private static HttpFailure ClientGone() => new(400, "the client closed the connection");
}
