using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;
using NETWebServer.Cache;
using NETWebServer.Core;
using NETWebServer.Http;
using NETWebServer.Logging;
using NETWebServer.Net.Tls;
using NETWebServer.Protocols.Cgi;
using NETWebServer.Protocols.Http1;
using NETWebServer.Upstream;
using HttpMethod = NETWebServer.Protocols.Http1.HttpMethod;

namespace NETWebServer.Proxy;

/// <summary>What is known about one try to get an answer, for the <c>$upstream_*</c> variables. Times are in milliseconds, or -1.</summary>
internal struct Attempt(ReadOnlyMemory<byte> address)
{
    public readonly ReadOnlyMemory<byte> Address = address;
    public int Status;
    public long ConnectMs = -1;
    public long HeadMs = -1;
    public long ResponseMs = -1;
    public long BodyBytes;
    public long BytesReceived;
    public long BytesSent;
}

/// <summary>Takes one request to another server and brings back the response. It stays with the request until that is logged.</summary>
internal sealed partial class ProxyRequest(ObjectPool<ProxyRequest> pool) : IRequestCleanup, ITimeoutHandler
{
    /// <summary>How often to look whether a waiting client is still there.</summary>
    private const long WatchMs = 1000;

    /// <summary>Room for the size line and the end of a chunk.</summary>
    private const int ChunkFrame = 8;

    /// <summary>How the body of a request is divided.</summary>
    private enum Framing
    {
        None,
        Chunked,
        FastCgi,
    }

    private readonly RequestBody _body = new();
    private readonly Choice _choice = new();
    private readonly Lock _watchLock = new();
    private TimerNode? _watch;
    private bool _isWatching;
    private bool _mayWatch;
    private volatile bool _isClientGone;

    private HttpExchange _exchange = null!;
    private ProxySettings _settings = null!;
    private Attempt[] _attempts = new Attempt[2];
    private int _attemptCount;
    private UpstreamConnection? _connection;

    // Where the request goes.
    private GroupUse _use = null!;
    private TlsClient? _tls;
    private string _tlsName = "";

    // The request head, the same for every try.
    private BufferLease _head;
    private int _headStart;
    private int _headLength;
    private ReadOnlyMemory<byte> _fixedBody;
    private bool _wantsUpgrade;
    private bool _mayKeep;

    public ReadOnlySpan<Attempt> Attempts => _attempts.AsSpan(0, _attemptCount);

    /// <summary>The host and port that the request went to, as in the configuration.</summary>
    public ProxyTarget? Target { get; private set; }

    /// <summary>The headers of the last response as <c>name: value\r\n</c>, if a variable needs them.</summary>
    public byte[] SavedHeaders { get; private set; } = [];

    /// <summary>What followed the body of the last response, in the same form.</summary>
    public byte[] SavedTrailers { get; private set; } = [];

    /// <summary>What a request holds from its first proxied location to the end.</summary>
    public static ProxyRequest Of(HttpExchange exchange, ObjectPool<ProxyRequest> pool)
    {
        if (exchange.ProxyState is ProxyRequest existing)
        {
            // Another location had it before an internal redirect.
            return existing;
        }

        ProxyRequest request = pool.Rent();
        request._exchange = exchange;
        exchange.ProxyState = request;
        exchange.AddCleanup(request);
        return request;
    }

    void IRequestCleanup.RequestEnded(HttpExchange exchange)
    {
        _body.Dispose();
        _exchange = null!;
        _settings = null!;
        _use = null!;
        _tls = null;
        _choice.Reset();
        StickyStatus = default;
        Array.Clear(_attempts, 0, _attemptCount);
        _attemptCount = 0;
        _fixedBody = default;
        _isClientGone = false;
        _errorOutputBytes = 0;
        Target = null;
        SavedHeaders = [];
        SavedTrailers = [];
        _upload = null;
        _uploadFailure = null;
        _isUploadStopped = false;
        pool.Return(this);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<PhaseResult> RunAsync(ProxySettings settings)
    {
        _settings = settings;
        _choice.Reset();
        if (settings.App is { } app && RefuseEarly(app))
        {
            return PhaseResult.Done;
        }

        CacheStatus = CacheStatus.None;
        ReadOnlyMemory<byte> dynamicUri = FindTarget();
        PrepareChoice();
        return settings.Cache is { } cache
            ? await RunCachedAsync(cache, dynamicUri).ConfigureAwait(false)
            : await FetchAsync(dynamicUri).ConfigureAwait(false);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<PhaseResult> FetchAsync(ReadOnlyMemory<byte> dynamicUri)
    {
        ProxySettings settings = _settings;

        // memcached would take a body for more commands.
        bool sendsBody = settings.PassBody && settings.Body is null && settings.App?.Key is null && !_exchange.IsMethodReplaced;
        if (sendsBody)
        {
            _exchange.IsBodyUntimed |= IsDuplex;
            await _body.PrepareAsync(
                _exchange, settings.BodyFolder ?? (_exchange.RequestContentLength < 0 ? settings.UnknownLengthFolder : null), wait: !IsDuplex).ConfigureAwait(false);
            if (_body.IsConsumed)
            {
                throw new HttpFailure(502, "the request body was already passed on and cannot be sent again");
            }
        }

        _fixedBody = settings.Body?.Evaluate(_exchange) ?? default;
        try
        {
            WriteHead(dynamicUri, sendsBody);
            return await TryServersAsync(sendsBody).ConfigureAwait(false);
        }
        finally
        {
            _head.Return();
            _head = default;
        }
    }

    // --- Choosing servers ---

    /// <summary>How the client's cookie was used: <c>NEW</c> without one, <c>HIT</c>, or <c>MISS</c> if its server cannot be used.</summary>
    public ReadOnlyMemory<byte> StickyStatus { get; private set; }

    /// <summary>Gives the group what it needs to find the same server again.</summary>
    private void PrepareChoice()
    {
        StickyStatus = default;
        if (_use.Key is { } key)
        {
            _choice.Key = key.Evaluate(_exchange);
        }
        else if (_use.Settings.Method == BalancingMethod.ClientAddress)
        {
            // Neighbours in an IPv4 network of 256 addresses stay together, as in nginx.
            Span<byte> address = stackalloc byte[16];
            BinaryPrimitives.WriteUInt128BigEndian(address, _exchange.Client.Address);
            _choice.Key = _exchange.Store(_exchange.Client.IsIPv4 ? address[12..15] : address);
        }

        if (_use.Sticky is { } sticky)
        {
            _choice.Token = sticky.Find(_exchange);
        }
    }

    private void SetStickyCookie(Peer peer)
    {
        if (_use.Sticky is not { } sticky)
        {
            return;
        }

        bool isSame = _choice.BelongsTo(peer);
        StickyStatus = isSame ? Hit : _choice.Token.IsEmpty ? New : Miss;
        if (!isSame || sticky.Expires is not null)
        {
            sticky.Set(_exchange, peer);
        }
    }

    private static readonly ReadOnlyMemory<byte> Hit = "HIT"u8.ToArray();
    private static readonly ReadOnlyMemory<byte> New = "NEW"u8.ToArray();
    private static readonly ReadOnlyMemory<byte> Miss = "MISS"u8.ToArray();

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<PhaseResult> TryServersAsync(bool sendsBody)
    {
        long started = PreciseTime.Milliseconds;
        int answer = 0;
        while (true)
        {
            Peer? peer = await _use.Group.SelectAsync(_choice).ConfigureAwait(false);
            if (peer is null)
            {
                if (answer == 0)
                {
                    answer = _use.Group.BusyStatus;
                    _failure = UseStale.Error;
                    Log(LogLevel.Error, answer == 503 ? "every worker is busy, and the queue is full or the wait was too long" : "no server can take the request", null);
                }

                break;
            }

            bool last = (_settings.MaxTries > 0 && _choice.Tried.Count >= _settings.MaxTries)
                || (_settings.TriesTimeoutMs > 0 && PreciseTime.Milliseconds - started >= _settings.TriesTimeoutMs);
            (PhaseResult? done, answer) = await TryAsync(peer, sendsBody, last).ConfigureAwait(false);
            if (done is not null)
            {
                return done.Value;
            }

            if (last || !_retry)
            {
                break;
            }
        }

        if (!TryUseOld(_failure) && !_isRefresh)
        {
            ErrorPages.Set(_exchange, answer);
        }

        return PhaseResult.Done;
    }

    // Whether the last try allows another one. Set together with its result.
    private bool _retry;

    /// <summary>Asks one server. Returns the final result, or null and the status to answer with if no other server helps.</summary>
    private async ValueTask<(PhaseResult? Done, int Answer)> TryAsync(Peer peer, bool sendsBody, bool last)
    {
        bool failed = false;
        bool? isError = null;
        bool finished = false;
        long started = PreciseTime.Milliseconds;
        int index = AddAttempt(peer);
        _retry = false;
        try
        {
            bool fresh = false;
            while (true)
            {
                UpstreamConnection? connection = fresh ? null : peer.TryTake(_tls, _tlsName, _settings.Wrap);
                if (connection is null)
                {
                    ConnectResult result = await peer.ConnectAsync(_tls, _tlsName, _settings.ConnectTimeoutMs, _settings.Wrap).ConfigureAwait(false);
                    if (result.Connection is null)
                    {
                        // Nothing was sent, so any request can go to another server.
                        failed = result.Problem.IsServersFault();
                        _failure = StaleFor(result.Problem);
                        _retry = MayRetry(FlagOf(result.Problem), wasSent: false);
                        Log(LogLevel.Error, result.Reason!, peer);
                        return (null, _attempts[index].Status = StatusOf(result.Problem));
                    }

                    connection = result.Connection;
                }

                _connection = connection;
                if (connection.Translator is FastCgiTransport records)
                {
                    records.ErrorOutput = this;
                }

                _attempts[index].ConnectMs = PreciseTime.Milliseconds - started;
                bool isSent = await SendAsync(connection, sendsBody).ConfigureAwait(false);
                _mayKeep &= isSent;
                _mayWatch = (isSent || !_exchange.HasRequestBody) && !_settings.IgnoresClientAbort && !_mayStore;
                StartWatching();
                bool ok = connection.Problem != UpstreamProblem.Timeout
                    && await connection.ReadHeadAsync(_settings.ReadTimeoutMs, _settings.MaxHeadBytes, _wantsUpgrade).ConfigureAwait(false);
                StopWatching();
                if (ok)
                {
                    break;
                }

                await EndUploadAsync().ConfigureAwait(false);
                if (connection.Translator is { WasRefused: true } && !fresh && !_body.IsConsumed)
                {
                    // The server has not looked at the request. That is how it says goodbye before a restart.
                    _connection = null;
                    connection.Dispose();
                    fresh = true;
                    continue;
                }

                if (connection is { IsReused: true, BytesReceived: 0, Problem: UpstreamProblem.Error } && !_body.IsConsumed
                    && (IsIdempotent || connection.BytesSent == 0))
                {
                    // The server closed the idle connection just as it was used. That is not a failure.
                    _connection = null;
                    connection.Dispose();
                    fresh = true;
                    continue;
                }

                failed = connection.Problem.IsServersFault();
                _failure = StaleFor(connection.Problem);
                _retry = MayRetry(FlagOf(connection.Problem), wasSent: connection.BytesSent > 0) && _use.Group.HasOther(_choice)
                    && (connection.BytesSent == 0 || last || _use.Group.TryRetry());
                Log(LogLevel.Error, connection.Reason! + HintFor(connection), peer);
                return (null, _attempts[index].Status = StatusOf(connection.Problem));
            }

            int status = _connection.Response.Status;
            _attempts[index].Status = status;
            _attempts[index].HeadMs = PreciseTime.Milliseconds - started;
            isError = status is 500 or 502 or 503 or 504;
            NextUpstream flag = FlagOf(status);
            if (flag != NextUpstream.None && !last && _settings.Next.HasFlag(flag) && MayRetry(flag, wasSent: true) && _use.Group.HasOther(_choice)
                && _use.Group.TryRetry())
            {
                failed = status is not (403 or 404);
                _failure = StaleFor(status);
                _retry = true;
                return (null, status);
            }

            PhaseResult passed = await PassOnAsync(_connection, peer).ConfigureAwait(false);
            await EndUploadAsync().ConfigureAwait(false);
            finished = _connection.IsBodyDone && _connection.Problem == UpstreamProblem.None;
            return (passed, 0);
        }
        catch (UpstreamFailure e)
        {
            await EndUploadAsync().ConfigureAwait(false);
            failed = e.Problem.IsServersFault();
            Log(LogLevel.Error, e.Message, peer);
            throw new HttpFailure(StatusOf(e.Problem), "the response from the server behind the proxy is not complete");
        }
        finally
        {
            EndWatch();
            await StopUploadAsync().ConfigureAwait(false);
            _attempts[index].ResponseMs = PreciseTime.Milliseconds - started;
            if (_connection is { } used)
            {
                _connection = null;
                _attempts[index].BytesReceived = used.BytesReceived;
                _attempts[index].BytesSent = used.BytesSent;
                used.Finish(finished && _mayKeep);
            }

            Attempt attempt = _attempts[index];
            _use.Group.Release(_choice, peer, new Outcome(failed, failed ? true : isError, attempt.HeadMs, attempt.ResponseMs));
        }
    }

    private bool IsIdempotent => _exchange.Method is HttpMethod.Get or HttpMethod.Head or HttpMethod.Put or HttpMethod.Delete or HttpMethod.Options or HttpMethod.Trace;

    private bool MayRetry(NextUpstream problem, bool wasSent) =>
        _settings.Next.HasFlag(problem) && problem != NextUpstream.None && !_body.IsConsumed
        && (!wasSent || IsIdempotent || _settings.Next.HasFlag(NextUpstream.NonIdempotent));

    private static NextUpstream FlagOf(UpstreamProblem problem) => problem switch
    {
        UpstreamProblem.Error or UpstreamProblem.LocalLimit => NextUpstream.Error,
        UpstreamProblem.Timeout => NextUpstream.Timeout,
        UpstreamProblem.InvalidResponse => NextUpstream.InvalidHeader,
        _ => NextUpstream.None,
    };

    private static NextUpstream FlagOf(int status) => status switch
    {
        403 => NextUpstream.Http403,
        404 => NextUpstream.Http404,
        429 => NextUpstream.Http429,
        500 => NextUpstream.Http500,
        502 => NextUpstream.Http502,
        503 => NextUpstream.Http503,
        504 => NextUpstream.Http504,
        _ => NextUpstream.None,
    };

    private static int StatusOf(UpstreamProblem problem) => problem switch
    {
        UpstreamProblem.Timeout => 504,
        UpstreamProblem.NoMemory or UpstreamProblem.LocalLimit => 503,
        _ => 502,
    };

    // --- Request ---

    /// <summary>Finds the group of servers and the TLS name. Returns the path if a variable gave one.</summary>
    private ReadOnlyMemory<byte> FindTarget()
    {
        ReadOnlyMemory<byte> uri = default;
        if (_settings.DynamicTarget is null)
        {
            Target = _settings.Target!;
            _use = _settings.Servers!;
        }
        else
        {
            ReadOnlyMemory<byte> text = _settings.DynamicTarget.Evaluate(_exchange);
            string address = Encoding.Latin1.GetString(text.Span);
            Target = _settings.IsGrpc ? ProxyTarget.ParseGrpc(address) : _settings.App is null ? ProxyTarget.Parse(address) : ProxyTarget.ParseServer(address, isSecure: false);
            if (Target is null || Target.SocketPath is not null
                || (_settings.App is not null && Target.Port < 0 && _settings.Upstreams.FindBlock(Target.Host) is null))
            {
                throw new HttpFailure(500, "the variables for the server behind the proxy make an address that is not valid");
            }

            _use = _settings.Upstreams.FindDynamic(Target.Host, Target.Port, Target.DefaultPort, _settings.Resolver)
                ?? throw new HttpFailure(503, "too many different addresses of servers come from variables");
            uri = text[^Target.Uri.Length..];
        }

        _tls = Target.IsSecure ? _settings.Tls : null;
        _tlsName = _tls is null ? "" : _settings.TlsName is null ? (Target.SocketPath is null ? Target.Host.Trim('[', ']') : Target.Authority) : Encoding.Latin1.GetString(_settings.TlsName.Evaluate(_exchange).Span);
        return uri;
    }

    private void WriteHead(ReadOnlyMemory<byte> dynamicUri, bool sendsBody)
    {
        BufferPool buffers = _exchange.Services.Buffers;
        foreach (BufferSize size in (ReadOnlySpan<BufferSize>)[BufferSize.Small, BufferSize.Medium, BufferSize.Large])
        {
            if (!buffers.TryRent(size, out _head))
            {
                throw new HttpFailure(503, "the memory budget is used up");
            }

            if (_settings.App is { } app)
            {
                if (TryWriteApp(app, _head.Span, sendsBody, out Range range))
                {
                    (_headStart, _headLength) = range.GetOffsetAndLength(_head.Length);
                    return;
                }
            }
            else
            {
                var writer = new ByteWriter(_head.Span);
                WriteHead(ref writer, dynamicUri.Span, sendsBody);
                if (!writer.Truncated)
                {
                    _headStart = 0;
                    _headLength = writer.Length;
                    return;
                }
            }

            _head.Return();
            _head = default;
        }

        throw new HttpFailure(431, "the request head for the server behind the proxy is too large");
    }

    private void WriteHead(ref ByteWriter writer, ReadOnlySpan<byte> dynamicUri, bool sendsBody)
    {
        writer.Append(_settings.Method ?? (_exchange.IsMethodReplaced || _mayStore ? "GET"u8 : _exchange.MethodName));
        writer.Append((byte)' ');
        int start = writer.Length;
        WriteUri(ref writer, dynamicUri);

        // The last check before the bytes leave: nothing may end the line early or add a second word.
        if (!HttpSyntax.IsTarget(writer.Written[start..]) && !writer.Truncated)
        {
            throw new HttpFailure(400, "the path for the server behind the proxy is not valid");
        }

        writer.Append(" HTTP/1.1\r\nHost: "u8);
        start = writer.Length;
        _settings.Host?.Write(_exchange, ref writer);
        if (writer.Length == start)
        {
            writer.Append(Target!.Authority);
        }

        CheckValue(ref writer, start);
        writer.Append("\r\n"u8);
        if (_settings.PassHeaders)
        {
            PassHeaders(ref writer);
        }

        foreach (SentHeader header in _settings.Headers)
        {
            int before = writer.Length;
            writer.Append(header.Name);
            writer.Append(": "u8);
            start = writer.Length;
            header.Value.Write(_exchange, ref writer);
            if (writer.Length == start)
            {
                // As in nginx, an empty value leaves the header out.
                writer.Rewind(before);
                continue;
            }

            CheckValue(ref writer, start);
            writer.Append("\r\n"u8);
        }

        WriteForwarding(ref writer);
        WriteConditions(ref writer);
        WriteFraming(ref writer, sendsBody);
        writer.Append("\r\n"u8);
    }

    private void WriteUri(ref ByteWriter writer, ReadOnlySpan<byte> dynamicUri)
    {
        ReadOnlySpan<byte> uri = _settings.DynamicTarget is null ? Target!.UriBytes : dynamicUri;
        if (_settings.DynamicTarget is not null && !uri.IsEmpty)
        {
            writer.Append(uri[0] == '?' ? "/"u8 : default);
            writer.Append(uri);
            return;
        }

        if (uri.IsEmpty || !_exchange.IsPathOfLocation)
        {
            if (_exchange.IsRawPathExact)
            {
                writer.Append(_exchange.PathAndQuery);
                return;
            }

            // The path as sent could mean something else to the other server than what the rules
            // here were checked against. It gets the form that was checked.
            UriText.Escape(ref writer, _exchange.Path, UriEscaping.Path);
        }
        else
        {
            writer.Append(uri);
            UriText.Escape(ref writer, _exchange.Path[Math.Min(_settings.LocationLength, _exchange.Path.Length)..], UriEscaping.Path);
        }

        if (!_exchange.Query.IsEmpty)
        {
            writer.Append((byte)'?');
            writer.Append(_exchange.Query);
        }
    }

    private void PassHeaders(ref ByteWriter writer)
    {
        for (int i = 0; i < _exchange.RequestHeaderCount; i++)
        {
            RequestHeader header = _exchange.GetRequestHeader(i);
            if (header.Known == KnownHeader.Host || !MayCross(header)
                || Ascii.EqualsIgnoreCase(header.Name, "x-forwarded-for"u8)
                || _settings.SetsHeader(header.Name))
            {
                continue;
            }

            writer.Append(header.Name);
            writer.Append(": "u8);
            writer.Append(header.Value);
            writer.Append("\r\n"u8);
        }
    }

    /// <summary>Whether a header of the client may reach the other server at all.</summary>
    private bool MayCross(RequestHeader header) =>
        header.Known is not (KnownHeader.ContentLength or KnownHeader.Expect)
        && !HeaderRules.IsHopByHop(header.Name, header.Known)
        && HeaderRules.IsPlainName(header.Name, _settings.AllowUnderscores)
        && (_exchange.IsPeerTrusted || !HeaderRules.IsForwarding(header.Name))

        // Old programs turn this one into a setting for their own outgoing requests (CVE-2016-5385).
        && !Ascii.EqualsIgnoreCase(header.Name, "proxy"u8)
        && !_exchange.IsConnectionHeader(header.Name)
        && !IsOnlyForClient(header);

    /// <summary>Tells the other server about the client, unless the configuration does that itself.</summary>
    private void WriteForwarding(ref ByteWriter writer)
    {
        if (!_settings.SetsHeader("X-Forwarded-For"u8))
        {
            writer.Append("X-Forwarded-For: "u8);
            ProxyVariables.WriteForwardedFor(_exchange, ref writer);
            writer.Append("\r\n"u8);
        }

        if (!_settings.SetsHeader("X-Forwarded-Proto"u8) && !IsPassed("X-Forwarded-Proto"u8))
        {
            writer.Append(_exchange.IsSecure ? "X-Forwarded-Proto: https\r\n"u8 : "X-Forwarded-Proto: http\r\n"u8);
        }

        if (!_settings.SetsHeader("X-Forwarded-Host"u8) && !IsPassed("X-Forwarded-Host"u8)
            && _exchange.TryGetHeader(KnownHeader.Host, out ReadOnlySpan<byte> host))
        {
            writer.Append("X-Forwarded-Host: "u8);
            writer.Append(host);
            writer.Append("\r\n"u8);
        }
    }

    /// <summary>Whether a trusted proxy in front of us has sent this header, and it was passed on.</summary>
    private bool IsPassed(ReadOnlySpan<byte> name) =>
        _settings.PassHeaders && _exchange.IsPeerTrusted && _exchange.TryGetHeader(name, out _) && !_exchange.IsConnectionHeader(name);

    /// <summary>Length, encoding and connection headers are always made here, from what is really sent.</summary>
    private void WriteFraming(ref ByteWriter writer, bool sendsBody)
    {
        BodyKind kind = sendsBody ? _body.Kind : BodyKind.None;
        if (_settings.Body is not null)
        {
            WriteLength(ref writer, _fixedBody.Length);
        }
        else if (kind != BodyKind.None && _body.Length >= 0)
        {
            WriteLength(ref writer, _body.Length);
        }
        else if (kind != BodyKind.None)
        {
            writer.Append("Transfer-Encoding: chunked\r\n"u8);
        }
        else if (_exchange.RequestContentLength == 0 || _exchange.Method is HttpMethod.Post or HttpMethod.Put or HttpMethod.Patch)
        {
            writer.Append("Content-Length: 0\r\n"u8);
        }

        if (_settings.IsGrpc && _exchange.TryGetHeader("te"u8, out ReadOnlySpan<byte> te) && Ascii.EqualsIgnoreCase(te, "trailers"u8))
        {
            // Some servers refuse calls without it.
            writer.Append("TE: trailers\r\n"u8);
        }

        _mayKeep = true;
        _wantsUpgrade = false;
        if (_settings.Connection is { } connection && Ascii.EqualsIgnoreCase(connection.Evaluate(_exchange).Span, "close"u8))
        {
            _mayKeep = false;
        }

        // Only a protocol that is known to be safe behind a proxy. "h2c", for example, would let a
        // client send requests that nobody here ever sees.
        if (_settings.Upgrade is { } upgrade && !_settings.IsHttp2 && _exchange.WantsUpgrade && _exchange.Method == HttpMethod.Get && !_exchange.HasRequestBody
            && Ascii.EqualsIgnoreCase(upgrade.Evaluate(_exchange).Span, "websocket"u8))
        {
            _wantsUpgrade = true;
            writer.Append("Connection: upgrade\r\nUpgrade: websocket\r\n"u8);
        }
        else if (!_mayKeep)
        {
            writer.Append("Connection: close\r\n"u8);
        }
    }

    private static void WriteLength(ref ByteWriter writer, long length)
    {
        writer.Append("Content-Length: "u8);
        writer.Append(length);
        writer.Append("\r\n"u8);
    }

    private static void CheckValue(ref ByteWriter writer, int start)
    {
        if (!HttpSyntax.IsFieldValue(writer.Written[start..]))
        {
            throw new HttpFailure(400, "a header for the server behind the proxy contains characters that are not allowed");
        }
    }

    /// <summary>
    /// Sends the request and returns whether all of it was sent. If not, the server may still have
    /// answered without reading everything, so the caller looks for an answer in any case.
    /// </summary>
    private async ValueTask<bool> SendAsync(UpstreamConnection connection, bool sendsBody)
    {
        long timeout = _settings.SendTimeoutMs;
        BodyKind kind = sendsBody ? _body.Kind : BodyKind.None;
        Framing framing = _settings.App?.Protocol == CgiProtocol.FastCgi ? Framing.FastCgi
            : kind == BodyKind.Stream && _body.Length < 0 ? Framing.Chunked
            : Framing.None;
        ReadOnlyMemory<byte> data = _settings.Body is not null ? _fixedBody : kind == BodyKind.None ? default : _body.Buffered;
        Memory<byte> head = _head.Memory[_headStart..];
        int frame = framing == Framing.None ? 0 : ChunkFrame;
        int end = _headLength;
        if (framing != Framing.Chunked && data.Length + (2 * frame) <= head.Length - end)
        {
            // Head and body in one packet.
            if (framing == Framing.FastCgi && !data.IsEmpty)
            {
                CgiEncoder.WriteRecordHeader(head.Span[end..], FastCgiRecord.Input, data.Length);
                end += frame;
            }

            data.CopyTo(head[end..]);
            end += data.Length;
            data = default;
            if (framing == Framing.FastCgi && kind is BodyKind.None or BodyKind.Memory)
            {
                CgiEncoder.WriteRecordHeader(head.Span[end..], FastCgiRecord.Input, 0);
                end += frame;
                framing = Framing.None;
            }
        }

        if (!await connection.SendAsync(head[..end], timeout).ConfigureAwait(false))
        {
            return false;
        }

        if (framing == Framing.None && !await connection.SendAsync(data, timeout).ConfigureAwait(false))
        {
            return false;
        }

        if (framing == Framing.None && kind is BodyKind.None or BodyKind.Memory)
        {
            return true;
        }

        // After a stream has begun, the request cannot be sent again.
        _body.IsConsumed |= kind == BodyKind.Stream;
        if (kind == BodyKind.Stream && IsDuplex)
        {
            // The server may answer before it has everything, and the client may wait for that answer.
            _upload = UploadAsync(connection, framing, framing == Framing.None ? default : data);
            return true;
        }

        return await SendRestAsync(connection, kind, framing, framing == Framing.None ? default : data).ConfigureAwait(false);
    }

    /// <summary>Sends the body from memory, then from the file or as the client sends it. Returns whether all of it was sent.</summary>
    private async ValueTask<bool> SendRestAsync(UpstreamConnection connection, BodyKind kind, Framing framing, ReadOnlyMemory<byte> first)
    {
        BufferLease buffer = RequestBody.Rent(_exchange);
        try
        {
            Memory<byte> room = framing == Framing.None ? buffer.Memory : buffer.Memory[ChunkFrame..^2];
            long position = 0;
            while (true)
            {
                int count = 0;
                if (!first.IsEmpty)
                {
                    count = Math.Min(first.Length, room.Length);
                    first[..count].CopyTo(room);
                    first = first[count..];
                }
                else if (kind == BodyKind.File && position < _body.Length)
                {
                    count = await RandomAccess.ReadAsync(_body.File, room, position).ConfigureAwait(false);
                    position += count > 0 ? count : throw new HttpFailure(500, "a saved request body is shorter than it was");
                }
                else if (kind == BodyKind.Stream)
                {
                    count = await _exchange.ReadBodyAsync(room).ConfigureAwait(false);
                }

                if (_isUploadStopped)
                {
                    return false;
                }

                if (count == 0)
                {
                    return framing switch
                    {
                        Framing.Chunked => await SendPieceAsync(connection, LastChunk).ConfigureAwait(false),
                        Framing.FastCgi => await connection.SendAsync(LastRecord, _settings.SendTimeoutMs).ConfigureAwait(false),
                        _ => true,
                    };
                }

                // A server that has refused the request may close the connection. Its answer is lost if more is sent then.
                ReadOnlyMemory<byte> piece = Frame(framing, buffer.Memory, count);
                if (connection.HasEarlyAnswer || !await SendPieceAsync(connection, piece).ConfigureAwait(false))
                {
                    return false;
                }
            }
        }
        finally
        {
            buffer.Return();
        }
    }

    private ValueTask<bool> SendPieceAsync(UpstreamConnection connection, ReadOnlyMemory<byte> piece) =>
        IsDuplex ? connection.SendWhileReadingAsync(piece, _settings.SendTimeoutMs) : connection.SendAsync(piece, _settings.SendTimeoutMs);

    // --- Both directions at once ---

    // Sends the body while the response is read already.
    private Task<bool>? _upload;
    private HttpFailure? _uploadFailure;
    private volatile bool _isUploadStopped;

    private bool IsDuplex => _settings.IsGrpc && _exchange.CanReadWhileWriting;

    private async Task<bool> UploadAsync(UpstreamConnection connection, Framing framing, ReadOnlyMemory<byte> first)
    {
        try
        {
            return await SendRestAsync(connection, BodyKind.Stream, framing, first).ConfigureAwait(false);
        }
        catch (HttpFailure e)
        {
            // The client is gone or has sent too much. The flow that reads the response must learn that.
            _uploadFailure = e;
            connection.Abort();
            return false;
        }
    }

    /// <summary>Waits for the end of the other direction. Its problem is the real one if both have failed.</summary>
    private async ValueTask EndUploadAsync()
    {
        await StopUploadAsync().ConfigureAwait(false);
        if (_uploadFailure is { } failure)
        {
            _uploadFailure = null;
            throw failure;
        }
    }

    private async ValueTask StopUploadAsync()
    {
        if (_upload is not { } upload)
        {
            return;
        }

        _upload = null;
        if (!upload.IsCompleted)
        {
            // The response is over, so nobody needs the rest of the request.
            _isUploadStopped = true;
            _mayKeep = false;
            _exchange.StopReadingBody();
            _connection?.Abort();
        }

        _mayKeep &= await upload.ConfigureAwait(false);
    }

    private static readonly ReadOnlyMemory<byte> LastChunk = "0\r\n\r\n"u8.ToArray();

    private static readonly ReadOnlyMemory<byte> LastRecord = MakeLastRecord();

    private static byte[] MakeLastRecord()
    {
        byte[] record = new byte[CgiEncoder.RecordHeaderBytes];
        CgiEncoder.WriteRecordHeader(record, FastCgiRecord.Input, 0);
        return record;
    }

    /// <summary>Puts the size in front of the data, and for a chunk a line end after it.</summary>
    private static ReadOnlyMemory<byte> Frame(Framing framing, Memory<byte> buffer, int count)
    {
        if (framing == Framing.None)
        {
            return buffer[..count];
        }

        if (framing == Framing.FastCgi)
        {
            CgiEncoder.WriteRecordHeader(buffer.Span, FastCgiRecord.Input, count);
            return buffer[..(ChunkFrame + count)];
        }

        Span<byte> size = stackalloc byte[ChunkFrame];
        var writer = new ByteWriter(size);
        writer.AppendFormatted(count, "x");
        writer.Append("\r\n"u8);
        int start = ChunkFrame - writer.Length;
        writer.Written.CopyTo(buffer.Span[start..]);
        "\r\n"u8.CopyTo(buffer.Span[(ChunkFrame + count)..]);
        return buffer[start..(ChunkFrame + count + 2)];
    }

    // --- Response ---

    private async ValueTask<PhaseResult> PassOnAsync(UpstreamConnection connection, Peer peer)
    {
        // The request is not sent again from here on. A slow client may keep the rest waiting for long.
        _head.Return();
        _head = default;
        Http1ResponseParser response = connection.Response;
        int status = response.Status;
        if (_settings.SavesHeaders)
        {
            SaveHeaders(connection);
        }

        if (_cache is not null && await TryCacheAsync(connection, peer).ConfigureAwait(false))
        {
            return PhaseResult.Done;
        }

        if (_settings.Accel.HasFlag(AccelHeaders.Redirect) && Find(connection, "X-Accel-Redirect"u8) is { Length: > 0 } inside)
        {
            return RedirectInside(connection, inside);
        }

        if (_settings.App?.Key is not null && status == 404)
        {
            // Nothing found. There is no page to pass on, so "error_page" can lead to the application.
            ErrorPages.Set(_exchange, 404);
            return PhaseResult.Done;
        }

        if (TryIntercept(connection, status))
        {
            return PhaseResult.Done;
        }

        _exchange.Status = status;
        bool mayReadAhead = !(_settings.Accel.HasFlag(AccelHeaders.Buffering)
            && Find(connection, "X-Accel-Buffering"u8) is { } buffering && Ascii.EqualsIgnoreCase(buffering, "no"u8));
        try
        {
            CopyHeaders(connection);
            SetStickyCookie(peer);
            if (_settings.App is { Key: not null } memcached)
            {
                DescribeValue(memcached, connection);
            }
        }
        catch (HttpFailure)
        {
            throw new UpstreamFailure(UpstreamProblem.InvalidResponse, "its response headers are too large to pass on");
        }

        if (status == 101)
        {
            return await Tunnel.RunAsync(_exchange, connection, _settings.ReadTimeoutMs).ConfigureAwait(false);
        }

        ResponseBody body = connection.BeginBody(_settings.Method is null ? _exchange.Method == HttpMethod.Head && !_mayStore : _settings.Method.AsSpan().SequenceEqual("HEAD"u8));
        long length = response.ContentLength;
        if (length >= 0)
        {
            _exchange.ContentLength = length;
        }
        else if (_settings.IsGrpc)
        {
            _exchange.IsLengthUnknown = true;
        }
        else if (!_exchange.ResponseHasBody)
        {
            // The answer to HEAD must not claim a length that the other server did not tell.
            _exchange.IsLengthUnknown = true;
        }

        _exchange.HasTrailers = _settings.IsGrpc && _exchange.CanSendTrailers;
        if (body == ResponseBody.None)
        {
            if (_exchange.ResponseHasBody)
            {
                _exchange.ContentLength = 0;
            }

            return PhaseResult.Done;
        }

        if (!_exchange.ResponseHasBody)
        {
            // "proxy_method" asked for more than the client did.
            return PhaseResult.Done;
        }

        if (_settings.ReadAheadBuffers > 1 && mayReadAhead)
        {
            await ReadAhead.CopyAsync(_exchange, connection, this, _settings.ReadAheadBuffers, _settings.ReadTimeoutMs).ConfigureAwait(false);
        }
        else
        {
            await CopyAsync(connection).ConfigureAwait(false);
        }

        PassTrailers(connection);
        return PhaseResult.Done;
    }

    /// <summary>Passes on the lines after the body, which tell whether a call of gRPC has worked.</summary>
    private void PassTrailers(UpstreamConnection connection)
    {
        const int Max = 14 * 1024;
        ReadOnlySpan<byte> trailers = connection.Translator is { } translator ? translator.Trailers : default;
        if (_settings.SavesTrailers)
        {
            SavedTrailers = trailers.ToArray();
        }

        if (trailers.IsEmpty || !_exchange.HasTrailers)
        {
            return;
        }

        if (trailers.Length > Max)
        {
            throw new UpstreamFailure(UpstreamProblem.InvalidResponse, "the lines after its response are too large to pass on");
        }

        byte[] passed = new byte[trailers.Length];
        int length = 0;
        while (!trailers.IsEmpty)
        {
            ReadOnlySpan<byte> line = trailers[..(trailers.IndexOf((byte)'\n') + 1)];
            trailers = trailers[line.Length..];
            ReadOnlySpan<byte> name = line[..line.IndexOf((byte)':')];
            if (KnownHeaders.Find(name) != KnownHeader.ContentLength && !_settings.Hides(name))
            {
                line.CopyTo(passed.AsSpan(length));
                length += line.Length;
            }
        }

        _exchange.Trailers = passed.AsMemory(0, length);
    }

    /// <summary>Uses a page of this server instead of the response, if the configuration has one for the status.</summary>
    private bool TryIntercept(UpstreamConnection connection, int status)
    {
        if (!_settings.InterceptErrors || status < 300 || !_exchange.Location.HasErrorPage(status))
        {
            return false;
        }

        byte[]? challenge = status == 401 ? Find(connection, "WWW-Authenticate"u8) : null;
        ErrorPages.Set(_exchange, status);
        if (challenge is not null)
        {
            _exchange.AddHeader("WWW-Authenticate"u8, challenge);
        }

        return true;
    }

    /// <summary>Counts body bytes for the current try.</summary>
    public void CountBody(int bytes) => _attempts[_attemptCount - 1].BodyBytes += bytes;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask CopyAsync(UpstreamConnection connection)
    {
        while (true)
        {
            ReadOnlyMemory<byte> part;
            ValueTask<ReadOnlyMemory<byte>> pending = connection.ReadBodyAsync(_settings.ReadTimeoutMs);
            if (pending.IsCompleted)
            {
                part = await pending.ConfigureAwait(false);
            }
            else
            {
                StartWatching();
                if (_settings.IsGrpc && !_exchange.HasStarted)
                {
                    // The client may wait for the head before it sends more.
                    try
                    {
                        await _exchange.WriteAsync(default).ConfigureAwait(false);
                    }
                    catch
                    {
                        // The read still uses the buffer of the connection.
                        connection.Abort();
                        _ = await pending.ConfigureAwait(false);
                        throw;
                    }
                }

                part = await pending.ConfigureAwait(false);
                StopWatching();
            }

            if (part.IsEmpty)
            {
                if (connection.Problem != UpstreamProblem.None)
                {
                    throw new UpstreamFailure(connection.Problem, connection.Reason!);
                }

                return;
            }

            CountBody(part.Length);
            await _exchange.WriteAsync(part).ConfigureAwait(false);
        }
    }

    private void CopyHeaders(UpstreamConnection connection)
    {
        Http1ResponseParser response = connection.Response;
        ReadOnlySpan<byte> head = connection.Head;
        foreach (ref readonly HeaderField field in response.Headers)
        {
            ReadOnlySpan<byte> name = field.Name.In(head);
            ReadOnlySpan<byte> value = field.Value.In(head);
            if (field.Known == KnownHeader.ContentType)
            {
                if (_exchange.ContentType.IsEmpty)
                {
                    _exchange.ContentType = _exchange.Store(value);
                }
            }
            else if (response.Status == 101 && field.Known == KnownHeader.Upgrade)
            {
                _exchange.AddHeader(name, value);
            }
            else if (field.Known == KnownHeader.ContentLength || (_settings.App is not null && Ascii.EqualsIgnoreCase(name, "status"u8))
                || HeaderRules.IsHopByHop(name, field.Known)
                || _settings.Hides(name) || response.IsNamedByConnection(head, name))
            {
                continue;
            }
            else if (Ascii.EqualsIgnoreCase(name, "location"u8))
            {
                _exchange.AddHeader(name, ChangeLocation(value));
            }
            else
            {
                _exchange.AddHeader(name, value);
            }
        }
    }

    /// <summary>Turns an address behind the proxy into the one that clients use.</summary>
    private ReadOnlySpan<byte> ChangeLocation(ReadOnlySpan<byte> value)
    {
        foreach (RedirectRule rule in _settings.Redirects)
        {
            ReadOnlySpan<byte> from = rule.From is null ? default : rule.From.Evaluate(_exchange).Span;
            if (rule.Regex is null ? !value.StartsWith(from) : !rule.Regex.Match(_exchange, value, rule.Slots))
            {
                continue;
            }

            ReadOnlySpan<byte> to = rule.To.Evaluate(_exchange).Span;
            byte[] changed = rule.Regex is null ? [.. to, .. value[from.Length..]] : to.ToArray();
            return HttpSyntax.IsFieldValue(changed) ? changed : throw new HttpFailure(502, "\"proxy_redirect\" made an address that is not valid");
        }

        return value;
    }

    /// <summary>Lets an application choose content that this server sends itself.</summary>
    private PhaseResult RedirectInside(UpstreamConnection connection, byte[] target)
    {
        List<(byte[] Name, byte[] Value)> kept = [];
        ReadOnlySpan<byte> head = connection.Head;
        foreach (ref readonly HeaderField field in connection.Response.Headers)
        {
            ReadOnlySpan<byte> name = field.Name.In(head);
            if (Ascii.EqualsIgnoreCase(name, "set-cookie"u8) || Ascii.EqualsIgnoreCase(name, "content-disposition"u8)
                || Ascii.EqualsIgnoreCase(name, "cache-control"u8) || Ascii.EqualsIgnoreCase(name, "expires"u8))
            {
                kept.Add((name.ToArray(), field.Value.In(head).ToArray()));
            }
        }

        PhaseResult result;
        _exchange.UseGet();
        if (target[0] == '@')
        {
            result = _exchange.RedirectTo(Encoding.UTF8.GetString(target));
        }
        else
        {
            int mark = target.AsSpan().IndexOf((byte)'?');
            byte[] path = new byte[target.Length];
            if (!PathNormalizer.TryNormalize(mark < 0 ? target : target.AsSpan(0, mark), path, out int length))
            {
                throw new UpstreamFailure(UpstreamProblem.InvalidResponse, "its X-Accel-Redirect header is not a valid path");
            }

            result = _exchange.Redirect(path.AsSpan(0, length), mark < 0 ? default : target.AsMemory(mark + 1));
        }

        foreach ((byte[] name, byte[] value) in kept)
        {
            _exchange.AddHeader(name, value);
        }

        return result;
    }

    private static byte[]? Find(UpstreamConnection connection, ReadOnlySpan<byte> name)
    {
        ReadOnlySpan<byte> head = connection.Head;
        foreach (ref readonly HeaderField field in connection.Response.Headers)
        {
            if (field.Name.Length == name.Length && Ascii.EqualsIgnoreCase(field.Name.In(head), name))
            {
                return field.Value.In(head).ToArray();
            }
        }

        return null;
    }

    private void SaveHeaders(UpstreamConnection connection)
    {
        ReadOnlySpan<byte> head = connection.Head[..connection.Response.Consumed];

        // Applications send no status line.
        SavedHeaders = head[(head.StartsWith("HTTP/"u8) ? head.IndexOf((byte)'\n') + 1 : 0)..].ToArray();
    }

    // --- Details ---

    private int AddAttempt(Peer peer)
    {
        if (_attemptCount == _attempts.Length)
        {
            Array.Resize(ref _attempts, _attempts.Length * 2);
        }

        _attempts[_attemptCount] = new Attempt(peer.Name);
        return _attemptCount++;
    }

    public void StartWatching()
    {
        if (!_mayWatch)
        {
            // Reading ahead would find the rest of the body instead of the end.
            return;
        }

        lock (_watchLock)
        {
            _isWatching = true;
            _exchange.Services.Timers.Schedule(_watch ??= new TimerNode(this), WatchMs);
        }
    }

    /// <summary>After this the client's connection is no longer looked at from another thread.</summary>
    /// <exception cref="HttpFailure">The client is gone, and the connection to the other server was closed.</exception>
    public void StopWatching()
    {
        EndWatch();
        if (_isClientGone)
        {
            // The number that nginx uses in its logs for this.
            throw new HttpFailure(499, "the client closed the connection before the server behind the proxy had answered");
        }
    }

    private void EndWatch()
    {
        lock (_watchLock)
        {
            if (_isWatching)
            {
                _isWatching = false;
                TimerWheel.Cancel(_watch!);
            }
        }
    }

    void ITimeoutHandler.OnTimeout()
    {
        lock (_watchLock)
        {
            if (!_isWatching)
            {
                return;
            }

            if (_exchange.IsClientGone)
            {
                // Nobody wants the answer any more, so the other server need not finish it.
                _isClientGone = true;
                _connection?.Abort();
                return;
            }

            _exchange.Services.Timers.Schedule(_watch!, WatchMs);
        }
    }

    private void Log(LogLevel level, string problem, Peer? peer)
    {
        ErrorLog log = _exchange.Services.Log;
        if (log.IsEnabled(level))
        {
            string server = peer is null ? "" : $" {Encoding.UTF8.GetString(peer.Name.Span)}";
            log.Write(level, LogEvent.UpstreamFailed,
                $"\"{_use.Settings.Name}\"{server}: {problem}, client {_exchange.Client}, request \"{Encoding.Latin1.GetString(_exchange.MethodName)} {Encoding.Latin1.GetString(_exchange.RawTarget)}\"");
        }
    }
}

/// <summary>The other server failed while its response was being passed on.</summary>
internal sealed class UpstreamFailure(UpstreamProblem problem, string reason) : Exception(reason)
{
    public UpstreamProblem Problem { get; } = problem;
}
