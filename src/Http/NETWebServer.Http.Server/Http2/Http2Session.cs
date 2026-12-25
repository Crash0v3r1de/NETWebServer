using NETWebServer.Core;
using NETWebServer.Logging;
using NETWebServer.Net;
using NETWebServer.Platform;
using NETWebServer.Protocols.Http2;

namespace NETWebServer.Http.Server;

/// <summary>
/// One HTTP/2 connection after its first bytes. One flow reads all frames, one flow at a time
/// writes, and each request runs on its own. They meet only inside one lock.
/// </summary>
internal sealed partial class Http2Session : ITimeoutHandler
{
    /// <summary>How much of a request body may wait for its handler, and with it memory for each stream.</summary>
    public const int StreamWindow = 64 * 1024;

    /// <summary>The same for all streams together.</summary>
    private const int ConnectionWindow = 1024 * 1024;

    /// <summary>A body must arrive at this average rate, as for HTTP/1.1.</summary>
    private const int MinBodyBytesPerSecond = 240;

    /// <summary>A client that waits must take at least this much within the send timeout.</summary>
    private const int MinProgressBytes = 16 * 1024;

    private const long LingerMs = 5000;

    /// <summary>
    /// How long the client has to close the connection itself once everything is answered. Firefox drops
    /// what a page has not read yet as soon as the server closes, even if all of it has arrived.
    /// </summary>
    private const long LeaveMs = 5000;

    /// <summary>How long to wait for the client to confirm that it opens no more streams.</summary>
    private const long RetireMs = 1000;

    private const long Never = long.MaxValue;

    /// <summary>Memory for the table of headers and the session itself.</summary>
    private const int BytesPerSession = 12 * 1024;

    private readonly Lock _gate = new();
    private readonly Http1Endpoint _endpoint;
    private readonly ListenerState _state;
    private readonly Transport _transport;
    private readonly long _connectionId;
    private readonly ProxyPreface? _preface;
    private readonly TimerNode _timer;
    private readonly HpackDecoder _decoder = new();
    private readonly Dictionary<int, Http2Exchange> _streams = [];
    private readonly Signal _drained = new();
    private readonly int _maxStreams;

    // Streams whose work has not ended. A reset stream still counts, because its work goes on for a while.
    private int _running;
    private int _requests;
    private int _lastStream;

    /// <summary>A GOAWAY frame was queued. No request is accepted any more.</summary>
    private bool _closing;
    private bool _retiring;
    private int _finalStream = int.MaxValue;

    /// <summary>The client broke the rules. What it sends is dropped.</summary>
    private bool _failed;

    /// <summary>The reader has ended.</summary>
    private bool _ended;

    private long _armedFor = Never;
    private long _idleDeadline = Never;
    private long _quietDeadline = Never;
    private long _quietLimit;
    private long _retireDeadline = Never;
    private long _headDeadline = Never;
    private long _sendDeadline = Never;
    private long _leaveDeadline = Never;
    private long _lingerDeadline = Never;

    /// <summary>The client had enough time to close the connection.</summary>
    private bool _isLate;

    public Http2Session(Http1Endpoint endpoint, ListenerState state, Transport transport, long connectionId, ProxyPreface? preface)
    {
        _endpoint = endpoint;
        _state = state;
        _transport = transport;
        _connectionId = connectionId;
        _preface = preface;
        _timer = new TimerNode(this);
        _maxStreams = Server.Http2MaxStreams;
    }

    private ServerSettings Server => _state.Settings.DefaultServer;

    public void CloseWhenIdle()
    {
        lock (_gate)
        {
            RetireWhenQuiet();
        }

        StartPump();
    }

    public bool CloseIfIdle()
    {
        lock (_gate)
        {
            if (_running > 0 || _pumping || _blockStream != 0)
            {
                return false;
            }

            _closing = true;
        }

        _transport.Close();
        return true;
    }

    /// <summary>Serves the connection until it ends. The caller disposes the transport.</summary>
    /// <param name="input">What was received so far, starting with the client's preface. The session returns the buffer.</param>
    /// <param name="start">Where unread bytes start.</param>
    /// <param name="end">Where they end.</param>
    public async Task RunAsync(BufferLease input, int start, int end)
    {
        _input = input;
        _start = start;
        _end = end;
        bool charged = _endpoint.Services.Budget.TryCharge(MemoryUse.Connections, BytesPerSession);
        try
        {
            if (!charged)
            {
                return;
            }

            _transport.AllowBothDirections();
            lock (_gate)
            {
                QueueFirstFrames();
                _idleDeadline = Now + Server.HeaderTimeoutMs;
                ArmTimer(_idleDeadline);
            }

            StartPump();
            await ReadAsync().ConfigureAwait(false);
        }
        finally
        {
            ValueTask<bool> drained = _drained.Arm();
            lock (_gate)
            {
                _ended = true;
                _closing = true;
                foreach (Http2Exchange exchange in _streams.Values)
                {
                    Drop(exchange);
                }

                _streams.Clear();
                CheckDrained();
            }

            if (_lingerDeadline == Never && _leaveDeadline == Never)
            {
                _transport.Abort();
            }
            else
            {
                _transport.Close();
            }

            _ = await drained.ConfigureAwait(false);
            _endpoint.Timers.Remove(_timer);
            _input.Return();
            _input = default;
            _block.Return();
            _block = default;
            if (charged)
            {
                _endpoint.Services.Budget.Release(MemoryUse.Connections, BytesPerSession);
            }
        }
    }

    // --- Streams ---

    /// <summary>Runs one request. It never throws.</summary>
    public async Task RunStreamAsync(Http2Exchange exchange)
    {
        bool completed = false;
        try
        {
            if (exchange.RejectStatus != 0)
            {
                exchange.Location = exchange.Server.Root;
                ErrorPages.Set(exchange, exchange.RejectStatus);
                completed = await exchange.CompleteAsync().ConfigureAwait(false);
            }
            else if (exchange.IsClientGone)
            {
                // Ended before it began, as in a flood of resets. It is only logged.
                exchange.Server = _state.Settings.FindServer(exchange.Host, exchange);
                exchange.Location = exchange.Server.Root;
            }
            else
            {
                exchange.Server = _state.Settings.FindServer(exchange.Host, exchange);
                completed = await _endpoint.Pipeline.RunAsync(exchange).ConfigureAwait(false)
                    && (exchange.IsEnded || await exchange.CompleteAsync().ConfigureAwait(false));
            }
        }
        catch (Exception e)
        {
            // An error here must cost one request, never the server.
            _endpoint.Log.Write(LogLevel.Critical, LogEvent.UnhandledError, "a request failed because of an error in the server", e);
            exchange.Status = exchange.Status == 0 ? 500 : exchange.Status;
        }

        exchange.Completed = completed;
        bool isOver;
        lock (_gate)
        {
            _running--;
            exchange.IsHandlerDone = true;
            if (!exchange.IsGone)
            {
                if (!exchange.LocalEnded)
                {
                    // Only a reset tells the client that the response is not complete.
                    Reset(exchange, exchange.DropConnection ? Http2Error.Cancel : Http2Error.Internal);
                }
                else
                {
                    if (!exchange.RemoteEnded)
                    {
                        // The response does not need the rest of the body.
                        Remember(exchange.StreamId);
                        QueueReset(exchange.StreamId, Http2Error.None);
                    }

                    _ = _streams.Remove(exchange.StreamId);
                    DiscardInput(exchange);
                }
            }

            if (_running == 0 && !_closing && !_retiring)
            {
                _idleDeadline = Now + Server.KeepAliveTimeoutMs;
                ArmTimer(_idleDeadline);
            }

            isOver = !exchange.InBatch;
            if (!isOver)
            {
                // The pump finishes it, once it is known whether the last bytes were sent.
                _running++;
                exchange.IsHandlerDone = true;
            }
        }

        if (isOver)
        {
            Finish(exchange);
        }

        StartPump();
        lock (_gate)
        {
            CheckDrained();
        }
    }

    /// <summary>Logs a request and gives its memory back. Nobody else uses the exchange any more.</summary>
    private void Finish(Http2Exchange exchange)
    {
        try
        {
            exchange.Settle(exchange.IsGone);
            _endpoint.Pipeline.Log(exchange);
            _endpoint.Services.Metrics.Count(exchange);
            exchange.Release();
            _state.Http2Exchanges.Return(exchange);
        }
        catch (Exception e)
        {
            _endpoint.Log.Write(LogLevel.Critical, LogEvent.UnhandledError, "a request could not be ended because of an error in the server", e);
        }
    }

    /// <summary>Ends a stream with an error.</summary>
    private void Reset(Http2Exchange exchange, Http2Error error)
    {
        if (exchange.IsGone)
        {
            return;
        }

        _ = _streams.Remove(exchange.StreamId);
        Remember(exchange.StreamId);
        QueueReset(exchange.StreamId, error);
        Drop(exchange);
    }

    /// <summary>Lets the handler of a stream find out that nobody waits for its answer.</summary>
    private void Drop(Http2Exchange exchange)
    {
        Volatile.Write(ref exchange.IsGone, true);
        _ = _sending.Remove(exchange);
        exchange.HeadPending = false;
        exchange.DataPending = default;
        exchange.EndPending = false;
        exchange.WriteDeadline = Never;
        exchange.ReadDeadline = Never;
        DiscardInput(exchange);
        exchange.Written.Set(false);
        exchange.Readable.Set(false);
    }

    private void DiscardInput(Http2Exchange exchange)
    {
        GiveCredit(exchange.Input.Length);
        exchange.Input.Clear();
    }

    private void CheckDrained()
    {
        if (_ended && _running == 0 && !_pumping)
        {
            _drained.Set(true);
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
            ArmTimer(_quietDeadline);
        }
    }

    /// <summary>
    /// Ends the connection without losing requests that are on their way: the client is told to open no more
    /// streams, and the last one is named after it had time to read that (RFC 9113, 6.8).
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
        QueueGoAway(Http2Error.None, int.MaxValue);
        RetirePing.CopyTo(QueueControl(8, Http2FrameType.Ping, Http2Flags.None, 0));
        _retireDeadline = Now + RetireMs;
        ArmTimer(_retireDeadline);
    }

    private static ReadOnlySpan<byte> RetirePing => "goodbye!"u8;

    /// <summary>Accepts no more requests. The connection ends after those in progress.</summary>
    private void GoAway(Http2Error error)
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        _idleDeadline = Never;
        _quietDeadline = Never;
        _retireDeadline = Never;
        _finalStream = _lastStream;
        QueueGoAway(error, _lastStream);
    }

    /// <summary>Ends the connection because of what the client sent.</summary>
    private void Fail(Http2Error error, string reason)
    {
        if (_endpoint.Log.IsEnabled(LogLevel.Info))
        {
            _endpoint.Log.Write(LogLevel.Info, LogEvent.RequestRejected, $"client {_transport.Client} broke the rules of HTTP/2: {reason} ({error})");
        }

        lock (_gate)
        {
            if (_failed)
            {
                return;
            }

            _failed = true;
            _closing = true;
            foreach (Http2Exchange exchange in _streams.Values)
            {
                Drop(exchange);
            }

            _streams.Clear();
            _finalStream = _lastStream;
            QueueGoAway(error, _lastStream);
        }

        StartPump();
    }

    private static long Now => Environment.TickCount64;

    /// <summary>Makes sure that the timer runs at this time or before.</summary>
    private void ArmTimer(long deadline)
    {
        if (deadline < _armedFor)
        {
            _armedFor = deadline;
            _endpoint.Timers.Schedule(_timer, Math.Max(deadline - Now, 0));
        }
    }

    /// <summary>One timer watches all time limits of the connection, and is set to the next one here.</summary>
    void ITimeoutHandler.OnTimeout()
    {
        bool abort = false;
        bool failed = false;
        lock (_gate)
        {
            long now = Now;
            if (_sendDeadline <= now || _lingerDeadline <= now)
            {
                abort = true;
            }

            if (_headDeadline <= now)
            {
                _headDeadline = Never;
                failed = true;
            }

            if (_leaveDeadline <= now)
            {
                _leaveDeadline = Never;
                _isLate = true;
            }

            if (_quietDeadline <= now)
            {
                Retire();
            }
            else if (_idleDeadline <= now || _retireDeadline <= now)
            {
                GoAway(Http2Error.None);
            }

            long next = Math.Min(Math.Min(_sendDeadline, Math.Min(_leaveDeadline, _lingerDeadline)), Math.Min(_headDeadline, Math.Min(Math.Min(_idleDeadline, _quietDeadline), _retireDeadline)));
            Http2Exchange? late = null;
            foreach (Http2Exchange exchange in _streams.Values)
            {
                if (exchange.WriteDeadline <= now)
                {
                    late = exchange;
                    continue;
                }

                if (exchange.ReadDeadline <= now)
                {
                    exchange.ReadDeadline = Never;
                    exchange.ReadTimedOut = true;
                    exchange.Readable.Set(true);
                }

                next = Math.Min(next, Math.Min(exchange.WriteDeadline, exchange.ReadDeadline));
            }

            if (late is not null)
            {
                // The client opened a stream and does not take the response. Others follow at once.
                Reset(late, Http2Error.Cancel);
                next = Math.Min(next, now);
            }

            _armedFor = Never;
            if (next != Never && !abort)
            {
                ArmTimer(next);
            }
        }

        if (abort)
        {
            _transport.Abort();
        }
        else if (failed)
        {
            Fail(Http2Error.EnhanceYourCalm, "headers arrived too slowly");
        }
        else
        {
            StartPump();
        }
    }
}
