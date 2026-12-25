using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using NETWebServer.Cache;
using NETWebServer.Core;
using NETWebServer.Http;
using NETWebServer.Logging;
using NETWebServer.Protocols.Http1;
using NETWebServer.Upstream;
using HttpMethod = NETWebServer.Protocols.Http1.HttpMethod;

namespace NETWebServer.Proxy;

/// <summary>The part that answers from the cache and fills it.</summary>
/// <remarks>
/// A response is stored as fast as the server sends it, while <see cref="_serving"/> passes it on as
/// fast as the client takes it. So a slow client keeps neither the server nor other clients waiting.
/// </remarks>
internal sealed partial class ProxyRequest
{
    /// <summary>Longer keys are not worth storing anything for.</summary>
    private const int MaxKeyBytes = 16 * 1024;

    private enum Step
    {
        /// <summary>Ask the server.</summary>
        Fetch,

        /// <summary>Send what <see cref="_old"/> holds.</summary>
        Send,

        /// <summary>The same, and then ask the server for a new response.</summary>
        SendAndRefresh,
    }

    /// <summary>Null if the request has nothing to do with a cache.</summary>
    private CacheSettings? _cache;
    private ReadOnlyMemory<byte> _keyText;

    /// <summary>Where the response belongs: the hash of the text, or that of one variant.</summary>
    private CacheKey _key;

    /// <summary>The headers that the variants depend on, if there is a list of them, and what makes it unique.</summary>
    private ReadOnlyMemory<byte> _variedBy;
    private ReadOnlyMemory<byte> _listId;
    private bool _isNewList;

    /// <summary>A stored response, which may be too old.</summary>
    private CachedResponse? _old;
    private bool _sendsOld;

    /// <summary>Others may wait for the response that this request fetches.</summary>
    private Flight? _flight;
    private bool _mayStore;
    private bool _invalidates;

    /// <summary>The client has its answer already. Nothing may touch the response any more.</summary>
    private bool _isRefresh;
    private UseStale _failure;

    private CacheFill? _fill;
    private Freshness? _freshness;
    private bool _isFilled;
    private Task? _serving;

    public CacheStatus CacheStatus { get; private set; }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>Whether the server is asked if the old response is still valid.</summary>
    private bool Revalidates => _mayStore && _cache!.Revalidate && _old is { Response: { Status: 200 } old } && (!old.ETag.IsEmpty || old.LastModified is not null);

    private async ValueTask<PhaseResult> RunCachedAsync(CacheSettings cache, ReadOnlyMemory<byte> uri)
    {
        _cache = cache;
        try
        {
            PhaseResult result = PhaseResult.Done;
            Step step = await LookUpAsync(cache, uri).ConfigureAwait(false);
            if (step == Step.Fetch)
            {
                result = await FetchAsync(uri).ConfigureAwait(false);
                await StoreAsync().ConfigureAwait(false);
                if (_serving is not null)
                {
                    await _serving.ConfigureAwait(false);
                }

                if (_sendsOld)
                {
                    await SendStoredAsync(_old!).ConfigureAwait(false);
                }

                return result;
            }

            await SendStoredAsync(_old!).ConfigureAwait(false);
            if (step == Step.SendAndRefresh && !_exchange.IsBuiltInPage)
            {
                await _exchange.EndAsync().ConfigureAwait(false);
                await RefreshAsync(uri).ConfigureAwait(false);
            }

            return result;
        }
        finally
        {
            await EndCachingAsync(cache).ConfigureAwait(false);
        }
    }

    private async ValueTask RefreshAsync(ReadOnlyMemory<byte> uri)
    {
        _isRefresh = true;
        try
        {
            await FetchAsync(uri).ConfigureAwait(false);
            await StoreAsync().ConfigureAwait(false);
        }
        catch (HttpFailure e)
        {
            // The client has a complete answer. The next request tries again.
            _exchange.Services.Log.Write(LogLevel.Info, LogEvent.CacheFailed, $"a response of the cache \"{_cache!.Zone.Options.Name}\" could not be refreshed: {e.Message}");
        }
    }

    private async ValueTask EndCachingAsync(CacheSettings cache)
    {
        // Before anything is waited for, because others wait for this.
        EndFlight(FlightEnd.Failed);
        if (_serving is not null)
        {
            _fill!.Fail();
            await _serving.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _serving = null;
        }

        if (CacheStatus != CacheStatus.None)
        {
            cache.Zone.Zone.CountRequest(CacheStatus);
        }

        _fill?.Dispose();
        _fill = null;
        _old?.Dispose();
        _old = null;
        _cache = null;
        _keyText = _variedBy = _listId = default;
        _isNewList = _sendsOld = _mayStore = _invalidates = _isRefresh = _isFilled = false;
        _failure = UseStale.None;
        _freshness = null;
    }

    private void EndFlight(FlightEnd end)
    {
        if (_flight is not null)
        {
            _cache!.Zone.Zone.End(_flight, end);
            _flight = null;
        }
    }

    // --- Before the server is asked ---

    private async ValueTask<Step> LookUpAsync(CacheSettings cache, ReadOnlyMemory<byte> uri)
    {
        CacheZone zone = cache.Zone.Zone;
        HttpMethod method = _exchange.Method;
        bool hasKey = TryMakeKey(cache, uri.Span);
        if (method is not (HttpMethod.Get or HttpMethod.Head))
        {
            _invalidates = hasKey && method is not (HttpMethod.Options or HttpMethod.Trace);
            return Step.Fetch;
        }

        CacheStatus = CacheStatus.Bypass;
        if (!hasKey || (_exchange.HasRequestBody && !_exchange.IsMethodReplaced) || (_settings.Upgrade is not null && _exchange.WantsUpgrade))
        {
            // A body can change the answer, but it is not part of the key.
            return Step.Fetch;
        }

        bool mayStore = (method == HttpMethod.Get || cache.ConvertHead) && !IsAnySet(cache.NoStore);
        if (IsAnySet(cache.Bypass))
        {
            using (await FindAsync(zone).ConfigureAwait(false))
            {
                _mayStore = mayStore;
                return Step.Fetch;
            }
        }

        bool hasAuthorization = HasAuthorization;
        long deadline = Environment.TickCount64 + cache.LockTimeoutMs;
        while (true)
        {
            if (await OpenFreshAsync(zone, hasAuthorization).ConfigureAwait(false))
            {
                CacheStatus = CacheStatus.Hit;
                return Step.Send;
            }

            CacheStatus = _old is null ? CacheStatus.Miss : CacheStatus.Expired;
            if (!mayStore || (_old is null && cache.MinUses > 1 && zone.CountUse(_key) < cache.MinUses))
            {
                return Step.Fetch;
            }

            if (hasAuthorization)
            {
                // Its answer is probably of no use to others, so they must not wait for it.
                _mayStore = true;
                return Step.Fetch;
            }

            CacheKey key = _key;
            _flight = zone.TryBegin(key, cache.LockAgeMs, out Flight? other);
            if (_flight is not null)
            {
                // The one before may have ended between the two calls.
                if (await OpenFreshAsync(zone, hasAuthorization).ConfigureAwait(false))
                {
                    EndFlight(FlightEnd.Stored);
                    CacheStatus = CacheStatus.Hit;
                    return Step.Send;
                }

                if (_key != key)
                {
                    EndFlight(FlightEnd.Failed);
                    continue;
                }

                _mayStore = true;
                CacheStatus = _old is null ? CacheStatus.Miss : CacheStatus.Expired;
                if (_old is not null && (_old.Freshness.MayUseWhileRevalidating(Now) || (cache.BackgroundUpdate && MayUseWhileUpdating(cache, _old))))
                {
                    CacheStatus = CacheStatus.Stale;
                    return Step.SendAndRefresh;
                }

                return Step.Fetch;
            }

            if (other is null)
            {
                // Known not to be storable.
                return Step.Fetch;
            }

            if (_old is not null && (_old.Freshness.MayUseWhileRevalidating(Now) || MayUseWhileUpdating(cache, _old)))
            {
                CacheStatus = CacheStatus.Updating;
                return Step.Send;
            }

            if (!cache.Lock)
            {
                _mayStore = true;
                return Step.Fetch;
            }

            if (!await CacheZone.WaitAsync(other, deadline - Environment.TickCount64).ConfigureAwait(false))
            {
                return Step.Fetch;
            }
        }
    }

    private static bool MayUseWhileUpdating(CacheSettings cache, CachedResponse old) => cache.UseStale.HasFlag(UseStale.Updating) && !old.Freshness.MustRevalidate;

    private bool HasAuthorization => _exchange.TryGetHeader("authorization"u8, out _);

    /// <summary>Opens what is stored into <see cref="_old"/>. Returns whether it is still fresh.</summary>
    private async ValueTask<bool> OpenFreshAsync(CacheZone zone, bool hasAuthorization)
    {
        _old?.Dispose();
        _old = null;
        _old = await FindAsync(zone).ConfigureAwait(false);
        if (_old is not null && hasAuthorization && !_old.Freshness.IsPublic)
        {
            _old.Dispose();
            _old = null;
        }

        return _old is not null && _old.Freshness.IsFresh(Now);
    }

    private async ValueTask<CachedResponse?> FindAsync(CacheZone zone)
    {
        _key = CacheKey.Of(_keyText.Span);
        _variedBy = _listId = default;
        CachedResponse? found = await zone.OpenAsync(_key, _keyText).ConfigureAwait(false);
        if (found is not { Response: { IsVariantList: true } list })
        {
            return found;
        }

        found.Dispose();
        _variedBy = list.Vary;
        _listId = list.ETag;
        _key = MakeVariantKey();
        return await zone.OpenAsync(_key, _keyText).ConfigureAwait(false);
    }

    /// <summary>Makes the text of the key. Returns false if it is too long.</summary>
    private bool TryMakeKey(CacheSettings cache, ReadOnlySpan<byte> uri)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxKeyBytes);
        try
        {
            var writer = new ByteWriter(buffer.AsSpan(0, MaxKeyBytes));
            if (cache.Key is not null)
            {
                cache.Key.Write(_exchange, ref writer);
            }
            else
            {
                WriteUsualKey(ref writer, uri);
            }

            _keyText = writer.Truncated ? default : _exchange.Store(writer.Written);
            return !_keyText.IsEmpty;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// What the client asked for, a space, and what the server is asked for. The first part has the
    /// name that the client used, because the server learns it and may put it into its answer.
    /// </summary>
    private void WriteUsualKey(ref ByteWriter writer, ReadOnlySpan<byte> uri)
    {
        writer.Append(_exchange.IsSecure ? "https://"u8 : "http://"u8);
        writer.Append(_exchange.TryGetHeader(KnownHeader.Host, out ReadOnlySpan<byte> host) ? host : _exchange.Host);
        writer.Append(_exchange.PathAndQuery);
        writer.Append((byte)' ');
        writer.Append(_settings.App is not null ? default : Target!.IsSecure ? "https://"u8 : "http://"u8);
        writer.Append(Target!.Authority);
        if (_settings.App is null)
        {
            WriteUri(ref writer, uri);
            return;
        }

        UriText.Escape(ref writer, _exchange.Path, UriEscaping.Path);
        writer.Append((byte)'?');
        writer.Append(_exchange.Query);
    }

    /// <summary>Uses the values that the server gets, which are not always those of the client.</summary>
    private CacheKey MakeVariantKey()
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(HttpExchange.MaxStoredBytes);
        try
        {
            var writer = new ByteWriter(buffer);
            ReadOnlySpan<byte> names = _variedBy.Span;
            foreach (Range range in names.Split((byte)','))
            {
                ReadOnlySpan<byte> name = names[range];
                writer.Append(name);
                WriteSentValue(ref writer, name);

                // No header value can contain this.
                writer.Append((byte)'\n');
            }

            return writer.Truncated
                ? throw new HttpFailure(431, "the headers that the response depends on are too large")
                : CacheKey.OfVariant(_keyText.Span, _listId.Span, writer.Written);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void WriteSentValue(ref ByteWriter writer, ReadOnlySpan<byte> name)
    {
        writer.Append((byte)':');
        if (_settings.App is null)
        {
            foreach (SentHeader header in _settings.Headers)
            {
                if (Ascii.EqualsIgnoreCase(header.Name, name))
                {
                    header.Value.Write(_exchange, ref writer);
                    writer.Append((byte)'\r');
                }
            }

            if (_settings.SetsHeader(name))
            {
                return;
            }

            if (Ascii.EqualsIgnoreCase(name, "host"u8))
            {
                _settings.Host?.Write(_exchange, ref writer);
                return;
            }

            if (Ascii.EqualsIgnoreCase(name, "x-forwarded-for"u8))
            {
                ProxyVariables.WriteForwardedFor(_exchange, ref writer);
                return;
            }

            // These are made from what the client sent in other ways.
            writer.Append(Ascii.EqualsIgnoreCase(name, "x-forwarded-proto"u8) && _exchange.IsSecure ? "https"u8 : default);
            if (Ascii.EqualsIgnoreCase(name, "x-forwarded-host"u8) && _exchange.TryGetHeader(KnownHeader.Host, out ReadOnlySpan<byte> host))
            {
                writer.Append(host);
            }

            writer.Append((byte)'\r');
        }

        for (int i = 0; i < _exchange.RequestHeaderCount; i++)
        {
            RequestHeader header = _exchange.GetRequestHeader(i);
            if (Ascii.EqualsIgnoreCase(header.Name, name))
            {
                writer.Append(header.Value);
                writer.Append((byte)'\r');
            }
        }
    }

    private bool IsAnySet(ValueTemplate[] conditions)
    {
        foreach (ValueTemplate condition in conditions)
        {
            ReadOnlySpan<byte> value = condition.Evaluate(_exchange).Span;
            if (!value.IsEmpty && !value.SequenceEqual("0"u8))
            {
                return true;
            }
        }

        return false;
    }

    // --- The request ---

    /// <summary>
    /// Whether a header of the client is left out because the response may be stored for others.
    /// Conditions and ranges are about what this client has. The rest makes some servers answer for
    /// another path or method, which would put a wrong response into the cache.
    /// </summary>
    private bool IsOnlyForClient(RequestHeader header) => _mayStore
        && (header.Known is KnownHeader.Range or KnownHeader.IfRange or KnownHeader.IfMatch or KnownHeader.IfNoneMatch or KnownHeader.IfModifiedSince or KnownHeader.IfUnmodifiedSince
            || Ascii.EqualsIgnoreCase(header.Name, "x-original-url"u8) || Ascii.EqualsIgnoreCase(header.Name, "x-rewrite-url"u8)
            || Ascii.EqualsIgnoreCase(header.Name, "x-http-method-override"u8) || Ascii.EqualsIgnoreCase(header.Name, "x-http-method"u8)
            || Ascii.EqualsIgnoreCase(header.Name, "x-method-override"u8));

    private void WriteConditions(ref ByteWriter writer)
    {
        if (!Revalidates)
        {
            return;
        }

        StoredResponse old = _old!.Response;
        if (!old.ETag.IsEmpty)
        {
            writer.Append("If-None-Match: "u8);
            writer.Append(old.ETag.Span);
            writer.Append("\r\n"u8);
        }

        if (old.LastModified is { } seconds)
        {
            Span<byte> date = stackalloc byte[HttpDate.Length];
            HttpDate.Write(date, seconds);
            writer.Append("If-Modified-Since: "u8);
            writer.Append(date);
            writer.Append("\r\n"u8);
        }
    }

    private void WriteConditions(ref Protocols.Cgi.CgiEncoder encoder)
    {
        if (!Revalidates)
        {
            return;
        }

        StoredResponse old = _old!.Response;
        if (!old.ETag.IsEmpty)
        {
            encoder.Add("HTTP_IF_NONE_MATCH"u8, old.ETag.Span);
        }

        if (old.LastModified is { } seconds)
        {
            Span<byte> date = stackalloc byte[HttpDate.Length];
            HttpDate.Write(date, seconds);
            encoder.Add("HTTP_IF_MODIFIED_SINCE"u8, date);
        }
    }

    // --- The response of the server ---

    /// <summary>Whether the old response can be sent instead of a failure. It is sent after the connection was given back.</summary>
    private bool TryUseOld(UseStale reason)
    {
        if (_cache is null || _old is null || reason == UseStale.None)
        {
            return false;
        }

        const UseStale Failures = UseStale.Error | UseStale.Timeout | UseStale.InvalidHeader | UseStale.Http500 | UseStale.Http502 | UseStale.Http503 | UseStale.Http504;
        bool may = (_cache.UseStale.HasFlag(reason) && !_old.Freshness.MustRevalidate) || (Failures.HasFlag(reason) && _old.Freshness.MayUseIfError(Now));
        if (may && !_isRefresh)
        {
            _sendsOld = true;
            CacheStatus = CacheStatus.Stale;
        }

        return may;
    }

    private static UseStale StaleFor(int status) => status switch
    {
        403 => UseStale.Http403,
        404 => UseStale.Http404,
        429 => UseStale.Http429,
        500 => UseStale.Http500,
        502 => UseStale.Http502,
        503 => UseStale.Http503,
        504 => UseStale.Http504,
        _ => UseStale.None,
    };

    private static UseStale StaleFor(UpstreamProblem problem) => problem switch
    {
        UpstreamProblem.Timeout => UseStale.Timeout,
        UpstreamProblem.InvalidResponse => UseStale.InvalidHeader,
        _ => UseStale.Error,
    };

    /// <summary>Stores the response or uses the old one. Returns false if the response is to be passed on as if there were no cache.</summary>
    private async ValueTask<bool> TryCacheAsync(UpstreamConnection connection, Peer peer)
    {
        CacheZone zone = _cache!.Zone.Zone;
        int status = connection.Response.Status;
        if (_invalidates)
        {
            if (status is >= 200 and < 400)
            {
                zone.Invalidate(CacheKey.Of(_keyText.Span));
            }

            return false;
        }

        if (status == 304 && Revalidates)
        {
            await RenewAsync(connection, zone).ConfigureAwait(false);
            connection.BeginBody(toHead: false);
            return true;
        }

        if (TryUseOld(StaleFor(status)))
        {
            return true;
        }

        if (!_mayStore)
        {
            return false;
        }

        if (!TryPrepareStoring(connection, zone, out bool isForNobody))
        {
            EndFlight(isForNobody ? FlightEnd.NotStorable : FlightEnd.Failed);
            if (_old is not null && status < 500)
            {
                // The server has replaced it with something that must not be stored.
                zone.Invalidate(_old.Key);
            }

            return _isRefresh;
        }

        bool passesOn = !_isRefresh && !TryIntercept(connection, status);
        if (passesOn)
        {
            try
            {
                SetHead(_fill!.Response, _freshness!, _fill.ExpectedLength, isHit: false);
                CopyCookies(connection);
                SetStickyCookie(peer);
            }
            catch (HttpFailure)
            {
                throw new UpstreamFailure(UpstreamProblem.InvalidResponse, "its response headers are too large to pass on");
            }
        }

        connection.BeginBody(toHead: false);
        if (passesOn)
        {
            _serving = SendFillAsync(_fill!);
        }

        await FillAsync(connection, _fill!).ConfigureAwait(false);
        return true;
    }

    /// <summary>Works out whether and where the response is stored.</summary>
    /// <param name="connection">Has the head of the response.</param>
    /// <param name="zone">The cache.</param>
    /// <param name="isForNobody">Whether the next request is likely to get a response that cannot be stored too.</param>
    private bool TryPrepareStoring(UpstreamConnection connection, CacheZone zone, out bool isForNobody)
    {
        Http1ResponseParser response = connection.Response;
        ReadOnlySpan<byte> head = connection.Head;
        isForNobody = false;
        if (IsAnySet(_cache!.NoStore))
        {
            return false;
        }

        isForNobody = true;
        var rules = new CacheRules(Now);
        byte[] kept = new byte[response.Consumed + (2 * response.Headers.Length)];
        var writer = new ByteWriter(kept);
        ReadOnlySpan<byte> type = default;
        ReadOnlySpan<byte> tag = default;
        ReadOnlySpan<byte> tags = default;
        long? modified = null;
        foreach (ref readonly HeaderField field in response.Headers)
        {
            ReadOnlySpan<byte> name = field.Name.In(head);
            ReadOnlySpan<byte> value = field.Value.In(head);
            rules.Read(name, value, _cache.Ignored);
            if (field.Known == KnownHeader.ContentType)
            {
                type = type.IsEmpty ? value : type;
                continue;
            }

            if ((Ascii.EqualsIgnoreCase(name, "x-accel-redirect"u8) && _settings.Accel.HasFlag(AccelHeaders.Redirect))
                || (Ascii.EqualsIgnoreCase(name, "x-accel-buffering"u8) && _settings.Accel.HasFlag(AccelHeaders.Buffering) && Ascii.EqualsIgnoreCase(value, "no"u8))
                || Ascii.EqualsIgnoreCase(name, "content-range"u8))
            {
                return false;
            }

            if (!IsKept(connection, name, field.Known))
            {
                continue;
            }

            if (Ascii.EqualsIgnoreCase(name, "etag"u8) && IsTag(value))
            {
                tag = value;
            }
            else if (Ascii.EqualsIgnoreCase(name, "last-modified"u8) && HttpDate.TryParse(value, Now, out long seconds))
            {
                modified = seconds;
            }
            else if (Ascii.EqualsIgnoreCase(name, "cache-tag"u8))
            {
                tags = value;
            }

            WriteLine(ref writer, name, value);
        }

        if (HeaderRules.StartsWith(type, "text/event-stream"u8)
            || rules.Decide(response.Status, _cache.ValidFor(response.Status), HasAuthorization) is not { } freshness)
        {
            return false;
        }

        FindPlace(rules.Vary);
        _freshness = freshness;
        var stored = new StoredResponse
        {
            Status = response.Status,
            Key = _keyText.ToArray(),
            ContentType = type.ToArray(),
            ETag = tag.ToArray(),
            LastModified = modified,
            Tags = ToTags(tags),
            Headers = writer.Written.ToArray(),
        };
        long length = response.BodyOf(toHead: false) == ResponseBody.None ? 0 : response.ContentLength;
        _fill = zone.TryFill(_key, stored, freshness, length);
        return _fill is not null;
    }

    /// <summary>Whether a header of the server is stored. Some belong to the connection or one client, and others are made anew.</summary>
    private bool IsKept(UpstreamConnection connection, ReadOnlySpan<byte> name, KnownHeader known) =>
        known != KnownHeader.ContentLength && !(_settings.App is not null && Ascii.EqualsIgnoreCase(name, "status"u8))
        && !HeaderRules.IsHopByHop(name, known) && !connection.Response.IsNamedByConnection(connection.Head, name)
        && !HeaderRules.StartsWith(name, "set-cookie"u8) && !Ascii.EqualsIgnoreCase(name, "age"u8) && !Ascii.EqualsIgnoreCase(name, "date"u8);

    private static void WriteLine(ref ByteWriter writer, ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        writer.Append(name);
        writer.Append(": "u8);
        writer.Append(value);
        writer.Append("\r\n"u8);
    }

    /// <summary>Chooses the key for a response that depends on these headers of the request.</summary>
    private void FindPlace(string? vary)
    {
        if (vary is null)
        {
            // It takes the place of a list, if there was one.
            _key = CacheKey.Of(_keyText.Span);
            return;
        }

        byte[] names = Encoding.ASCII.GetBytes(vary);
        if (!_variedBy.Span.SequenceEqual(names))
        {
            _isNewList = true;
            _variedBy = names;
            _listId = RandomNumberGenerator.GetBytes(16);
            _key = MakeVariantKey();
        }
    }

    /// <summary>The names in the form that <see cref="StoredResponse.Tags"/> needs. They are separated by commas or spaces.</summary>
    private static byte[] ToTags(ReadOnlySpan<byte> value)
    {
        if (value.IsEmpty)
        {
            return [];
        }

        byte[] tags = [(byte)' ', .. value, (byte)' '];
        tags.AsSpan().Replace((byte)',', (byte)' ');
        tags.AsSpan().Replace((byte)'\t', (byte)' ');
        return tags;
    }

    private static bool IsTag(ReadOnlySpan<byte> value)
    {
        value = value.StartsWith("W/"u8) ? value[2..] : value;
        return value.Length >= 2 && value[0] == '"' && value[^1] == '"' && !value[1..^1].Contains((byte)'"');
    }

    /// <summary>A cookie is for this client only, even if the configuration says that the rest may be stored.</summary>
    private void CopyCookies(UpstreamConnection connection)
    {
        ReadOnlySpan<byte> head = connection.Head;
        foreach (ref readonly HeaderField field in connection.Response.Headers)
        {
            ReadOnlySpan<byte> name = field.Name.In(head);
            if (Ascii.EqualsIgnoreCase(name, "set-cookie"u8) && !_settings.Hides(name))
            {
                _exchange.AddHeader(name, field.Value.In(head));
            }
        }
    }

    private async ValueTask FillAsync(UpstreamConnection connection, CacheFill fill)
    {
        long position = 0;
        while (true)
        {
            ReadOnlyMemory<byte> part = await connection.ReadBodyAsync(_settings.ReadTimeoutMs).ConfigureAwait(false);
            if (part.IsEmpty)
            {
                if (connection.Problem != UpstreamProblem.None)
                {
                    EndFlight(FlightEnd.Failed);
                    fill.Fail();
                    throw new UpstreamFailure(connection.Problem, connection.Reason!);
                }

                fill.Finish();
                _isFilled = true;
                return;
            }

            CountBody(part.Length);
            if (!await fill.TryAddAsync(part).ConfigureAwait(false))
            {
                // Too large, or the disk is full. The client still gets all of it.
                EndFlight(FlightEnd.NotStorable);
                fill.Stop();
                if (_serving is not null)
                {
                    await _serving.ConfigureAwait(false);
                    await PassRestAsync(connection, part, position).ConfigureAwait(false);
                }

                return;
            }

            position += part.Length;
        }
    }

    /// <summary>Goes on without the cache, once the client has everything that is in it.</summary>
    private async ValueTask PassRestAsync(UpstreamConnection connection, ReadOnlyMemory<byte> part, long position)
    {
        if (!_exchange.ResponseHasBody || _exchange.IsBuiltInPage)
        {
            return;
        }

        long start = _exchange.RangeStart;
        long end = _exchange.ContentLength is { } length ? start + length : long.MaxValue;
        while (position < end)
        {
            if (part.IsEmpty)
            {
                if (connection.Problem != UpstreamProblem.None)
                {
                    throw new UpstreamFailure(connection.Problem, connection.Reason!);
                }

                return;
            }

            int skip = (int)Math.Clamp(start - position, 0, part.Length);
            int count = (int)Math.Min(part.Length, end - position) - skip;
            if (count > 0)
            {
                await _exchange.WriteAsync(part.Slice(skip, count)).ConfigureAwait(false);
            }

            position += part.Length;
            part = await connection.ReadBodyAsync(_settings.ReadTimeoutMs).ConfigureAwait(false);
            CountBody(part.Length);
        }
    }

    /// <summary>Puts a complete response into the cache.</summary>
    private async ValueTask StoreAsync()
    {
        if (!_isFilled)
        {
            return;
        }

        CacheZone zone = _cache!.Zone.Zone;
        if (_isNewList)
        {
            await zone.StoreVariantListAsync(_fill!.Response.Key, _variedBy, _listId, _freshness!).ConfigureAwait(false);
        }

        await zone.CommitAsync(_fill!, _flight).ConfigureAwait(false);
        EndFlight(FlightEnd.Failed);
    }

    /// <summary>The server says that the old response is still valid.</summary>
    private async ValueTask RenewAsync(UpstreamConnection connection, CacheZone zone)
    {
        CachedResponse old = _old!;
        Freshness? freshness = Renew(connection, old.Response, out bool isSame);
        if (freshness is not null && isSame)
        {
            if (Update(connection, old.Response) is not { } updated)
            {
                await zone.RenewAsync(old, freshness).ConfigureAwait(false);
            }
            else if (!await zone.ReplaceAsync(old, updated, freshness, _flight).ConfigureAwait(false))
            {
                zone.Invalidate(old.Key);
            }

            EndFlight(FlightEnd.Stored);
        }
        else
        {
            zone.Invalidate(old.Key);
            EndFlight(freshness is null ? FlightEnd.NotStorable : FlightEnd.Failed);
        }

        CacheStatus = CacheStatus.Revalidated;
        _sendsOld = !_isRefresh;
    }

    /// <summary>The new headers count, and the stored ones where there is no new one (RFC 9111, 3.2).</summary>
    private Freshness? Renew(UpstreamConnection connection, StoredResponse old, out bool isSame)
    {
        isSame = true;
        var rules = new CacheRules(Now);
        ReadOnlySpan<byte> head = connection.Head;
        foreach (ref readonly HeaderField field in connection.Response.Headers)
        {
            ReadOnlySpan<byte> name = field.Name.In(head);
            ReadOnlySpan<byte> value = field.Value.In(head);
            rules.Read(name, value, _cache!.Ignored);
            if (Ascii.EqualsIgnoreCase(name, "etag"u8) && !old.ETag.IsEmpty)
            {
                isSame = WithoutWeak(value).SequenceEqual(WithoutWeak(old.ETag.Span));
            }
        }

        foreach (HeaderLine line in new HeaderLines(old.Headers))
        {
            if (Find(connection, line.Name.Span) is null)
            {
                rules.Read(line.Name.Span, line.Value.Span, _cache!.Ignored);
            }
        }

        // Now it depends on other headers, so it belongs to another place.
        isSame &= rules.Vary is null ? _variedBy.IsEmpty : _variedBy.Span.SequenceEqual(Encoding.ASCII.GetBytes(rules.Vary));
        return rules.Decide(old.Status, _cache!.ValidFor(old.Status), hadAuthorization: false);
    }

    /// <summary>The stored response with the headers that the server has changed, or null if there are none.</summary>
    /// <remarks>
    /// Headers about the form of the body stay, because the body is the old one (RFC 9111, 3.2). A new
    /// Expires alone is no change: many servers send one each time, and <see cref="SetHead"/> replaces it.
    /// </remarks>
    private StoredResponse? Update(UpstreamConnection connection, StoredResponse old)
    {
        ReadOnlySpan<byte> head = connection.Head;
        var changed = new List<(byte[] Name, byte[] Value)>();
        foreach (ref readonly HeaderField field in connection.Response.Headers)
        {
            ReadOnlySpan<byte> name = field.Name.In(head);
            if (IsKept(connection, name, field.Known) && !HeaderRules.StartsWith(name, "content-encoding"u8) && !HeaderRules.StartsWith(name, "content-type"u8)
                && !HeaderRules.StartsWith(name, "content-range"u8) && !Ascii.EqualsIgnoreCase(name, "etag"u8))
            {
                changed.Add((name.ToArray(), field.Value.In(head).ToArray()));
            }
        }

        var before = new List<HeaderLine>();
        foreach (HeaderLine line in new HeaderLines(old.Headers))
        {
            before.Add(line);
        }

        static bool IsSameName(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) => Ascii.EqualsIgnoreCase(a, b);
        bool isChanged = changed.Exists(c => !IsSameName(c.Name, "expires"u8)
            && !changed.Where(o => IsSameName(o.Name, c.Name)).Select(o => Encoding.Latin1.GetString(o.Value))
                .SequenceEqual(before.Where(o => IsSameName(o.Name.Span, c.Name)).Select(o => Encoding.Latin1.GetString(o.Value.Span))));
        if (!isChanged)
        {
            return null;
        }

        List<(ReadOnlyMemory<byte> Name, ReadOnlyMemory<byte> Value)> all =
        [
            .. before.Where(o => !changed.Exists(c => IsSameName(o.Name.Span, c.Name))).Select(o => (o.Name, o.Value)),
            .. changed.Select(c => ((ReadOnlyMemory<byte>)c.Name, (ReadOnlyMemory<byte>)c.Value)),
        ];
        byte[] text = new byte[all.Sum(l => l.Name.Length + l.Value.Length + 4)];
        var writer = new ByteWriter(text);
        ReadOnlyMemory<byte> tags = default;
        long? modified = null;
        foreach ((ReadOnlyMemory<byte> name, ReadOnlyMemory<byte> value) in all)
        {
            WriteLine(ref writer, name.Span, value.Span);
            if (IsSameName(name.Span, "cache-tag"u8))
            {
                tags = value;
            }
            else if (IsSameName(name.Span, "last-modified"u8) && HttpDate.TryParse(value.Span, Now, out long seconds))
            {
                modified = seconds;
            }
        }

        return new StoredResponse
        {
            Status = old.Status,
            Key = old.Key,
            ContentType = old.ContentType,
            ETag = old.ETag,
            LastModified = modified,
            Tags = ToTags(tags.Span),
            Headers = text,
        };
    }

    private static ReadOnlySpan<byte> WithoutWeak(ReadOnlySpan<byte> tag) => tag.StartsWith("W/"u8) ? tag[2..] : tag;

    // --- The response to the client ---

    /// <summary>Prepares status and headers from a stored response.</summary>
    /// <param name="stored">The response.</param>
    /// <param name="freshness">How old it is.</param>
    /// <param name="length">The length of the body, or -1 if it is not known.</param>
    /// <param name="isHit">Whether it was stored before this request.</param>
    private void SetHead(StoredResponse stored, Freshness freshness, long length, bool isHit)
    {
        bool isComplete = stored.Status == 200 && length >= 0;
        _exchange.Status = stored.Status;
        _exchange.ContentType = stored.ContentType;
        _exchange.Date = freshness.Date;
        Span<byte> date = stackalloc byte[HttpDate.Length];
        foreach (HeaderLine line in new HeaderLines(stored.Headers))
        {
            ReadOnlySpan<byte> name = line.Name.Span;
            ReadOnlySpan<byte> value = line.Value.Span;
            if (_settings.Hides(name) || (isComplete && Ascii.EqualsIgnoreCase(name, "accept-ranges"u8)))
            {
                continue;
            }

            if (stored.Status == 200 && !stored.ETag.IsEmpty && Ascii.EqualsIgnoreCase(name, "etag"u8))
            {
                _exchange.ETag = stored.ETag;
            }
            else if (stored.Status == 200 && stored.LastModified is not null && Ascii.EqualsIgnoreCase(name, "last-modified"u8))
            {
                _exchange.LastModified = stored.LastModified;
            }
            else if (Ascii.EqualsIgnoreCase(name, "location"u8))
            {
                _exchange.AddHeader(name, ChangeLocation(value));
            }
            else if (isHit && Ascii.EqualsIgnoreCase(name, "expires"u8) && IsRenewedExpiry(stored, value, freshness))
            {
                HttpDate.Write(date, freshness.Until);
                _exchange.AddHeader(name, date);
            }
            else
            {
                _exchange.AddHeader(name, value);
            }
        }

        // Conditions and ranges of the client are answered here.
        _exchange.AcceptsRanges = isComplete;
        _exchange.ContentLength = length >= 0 ? length : null;
        _exchange.IsLengthUnknown = length < 0 && _exchange.Method == HttpMethod.Head;
        long age = Math.Max(Now - freshness.Since, 0);
        if (isHit || age > 0)
        {
            Span<byte> digits = stackalloc byte[20];
            age.TryFormat(digits, out int count, default, System.Globalization.CultureInfo.InvariantCulture);
            _exchange.AddHeader("Age"u8, digits[..count]);
        }
    }

    /// <summary>Whether the time in the stored header was made longer later, because the server said that the response is still valid.</summary>
    private bool IsRenewedExpiry(StoredResponse stored, ReadOnlySpan<byte> value, Freshness freshness)
    {
        if (_cache!.Ignored.HasFlag(IgnoredHeaders.Expires) || !freshness.IsFresh(Now) || !HttpDate.TryParse(value, Now, out long until) || until > Now)
        {
            return false;
        }

        // Otherwise an old date may be meant for clients, while the cache follows another header.
        foreach (HeaderLine line in new HeaderLines(stored.Headers))
        {
            if (Ascii.EqualsIgnoreCase(line.Name.Span, "cache-control"u8) || Ascii.EqualsIgnoreCase(line.Name.Span, "x-accel-expires"u8))
            {
                return false;
            }
        }

        return true;
    }

    private async ValueTask SendStoredAsync(CachedResponse cached)
    {
        StoredResponse stored = cached.Response;
        if (_settings.SavesHeaders)
        {
            SavedHeaders = stored.Headers.ToArray();
        }

        if (_settings.InterceptErrors && stored.Status >= 300 && _exchange.Location.HasErrorPage(stored.Status))
        {
            ErrorPages.Set(_exchange, stored.Status);
            return;
        }

        SetHead(stored, cached.Freshness, stored.BodyLength, isHit: true);
        if (cached.IsInMemory && !_exchange.TryGetHeader(KnownHeader.Range, out _))
        {
            // The connection sends head and body together, after this has ended.
            _exchange.SetResponse(stored.Status, stored.ContentType, cached.Body);
            return;
        }

        _exchange.PrepareHead();
        if (!_exchange.ResponseHasBody || _exchange.IsBuiltInPage)
        {
            return;
        }

        long position = _exchange.RangeStart;
        long end = position + (_exchange.ContentLength ?? stored.BodyLength);
        if (cached.IsInMemory)
        {
            await _exchange.WriteAsync(cached.Body[(int)position..(int)end]).ConfigureAwait(false);
            return;
        }

        BufferLease buffer = _exchange.Services.Buffers.TryRent(BufferSize.Large, out BufferLease lease) ? lease : throw new HttpFailure(503, "the memory budget is used up");
        try
        {
            while (position < end)
            {
                int count = await cached.ReadAsync(position, buffer.Memory[..(int)Math.Min(buffer.Length, end - position)]).ConfigureAwait(false);
                if (count == 0)
                {
                    throw new HttpFailure(500, "a file of the cache is shorter than it was");
                }

                await _exchange.WriteAsync(buffer.Memory[..count]).ConfigureAwait(false);
                position += count;
            }
        }
        catch (IOException e)
        {
            throw new HttpFailure(500, $"a file of the cache could not be read: {e.Message}");
        }
        finally
        {
            buffer.Return();
        }
    }

    /// <summary>Passes a response on while it is being stored.</summary>
    private async Task SendFillAsync(CacheFill fill)
    {
        _exchange.PrepareHead();
        if (!_exchange.ResponseHasBody || _exchange.IsBuiltInPage)
        {
            return;
        }

        long position = _exchange.RangeStart;
        long end = _exchange.ContentLength is { } length ? position + length : long.MaxValue;
        BufferLease buffer = RequestBody.Rent(_exchange);
        try
        {
            while (position < end)
            {
                int count = await fill.ReadAsync(position, buffer.Memory[..(int)Math.Min(buffer.Length, end - position)]).ConfigureAwait(false);
                if (count == 0)
                {
                    return;
                }

                await _exchange.WriteAsync(buffer.Memory[..count]).ConfigureAwait(false);
                position += count;
            }
        }
        catch (IOException e)
        {
            throw new HttpFailure(502, e.Message);
        }
        finally
        {
            buffer.Return();
        }
    }
}

/// <summary>One line of <see cref="StoredResponse.Headers"/>.</summary>
internal readonly record struct HeaderLine(ReadOnlyMemory<byte> Name, ReadOnlyMemory<byte> Value);

/// <summary>Goes through lines of the form <c>name: value\r\n</c>.</summary>
internal struct HeaderLines(ReadOnlyMemory<byte> text)
{
    private ReadOnlyMemory<byte> _rest = text;

    public HeaderLine Current { get; private set; }

    public readonly HeaderLines GetEnumerator() => this;

    public bool MoveNext()
    {
        int end = _rest.Span.IndexOf("\r\n"u8);
        int colon = _rest.Span.IndexOf(": "u8);
        if (end < 0 || colon < 0 || colon > end)
        {
            return false;
        }

        Current = new HeaderLine(_rest[..colon], _rest[(colon + 2)..end]);
        _rest = _rest[(end + 2)..];
        return true;
    }
}
