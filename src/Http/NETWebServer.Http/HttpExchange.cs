using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using NETWebServer.Core;
using NETWebServer.Net;
using NETWebServer.Net.Tls;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Http;

/// <summary>A request that cannot be served. Handlers may throw it before or after the response has started.</summary>
public sealed class HttpFailure(int status, string reason) : Exception(reason)
{
    public int Status { get; } = status;
}

/// <summary>One header line of a request.</summary>
public readonly ref struct RequestHeader(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value, KnownHeader known)
{
    public ReadOnlySpan<byte> Name { get; } = name;

    public ReadOnlySpan<byte> Value { get; } = value;

    public KnownHeader Known { get; } = known;
}

/// <summary>
/// One request and its response, whatever the HTTP version. Objects are reused for later requests,
/// so nothing may keep a reference after the request ends.
/// </summary>
/// <remarks>
/// Request data is exposed as bytes in the connection's buffer. No strings are created unless a
/// feature asks for them.
/// </remarks>
public abstract class HttpExchange
{
    /// <summary>The most bytes a response's own headers may use. With the server's headers they fit one 32 KB buffer.</summary>
    public const int MaxResponseHeaderBytes = 28 * 1024;

    /// <summary>The groups <c>$1</c> to <c>$9</c>.</summary>
    public const int MaxCaptures = 9;

    /// <summary>The most memory for values that directives work out for one request.</summary>
    public const int MaxStoredBytes = 64 * 1024;

    /// <summary>nginx's limit for internal redirects and rewrites of one request.</summary>
    private const int MaxRedirects = 10;

    private const int MaxVariableDepth = 16;

    private byte[] _path = [];
    private byte[] _otherPath = [];
    private byte[] _headers = new byte[512];
    private int _headerLength;
    private int _pathLength;
    private bool _pathIsRaw;
    private ReadOnlyMemory<byte> _query;
    private bool _queryIsRaw = true;

    // Values that directives work out for this request, one after another. Older memory stays valid
    // when the array is replaced by a larger one.
    private byte[] _stored = [];
    private int _storedLength;
    private readonly (int Start, int Length)[] _captures = new (int, int)[MaxCaptures];
    private int _captureCount;
    private (int Start, int Length)[] _variables = [];
    private int _variableDepth;
    private int _redirects;
    private readonly List<IRequestCleanup> _cleanups = [];
    private UInt128 _requestId;

    // --- Request ---

    public HttpMethod Method { get; protected set; }

    /// <summary>The method as sent.</summary>
    public abstract ReadOnlySpan<byte> MethodName { get; }

    /// <summary>The method of the client's request, also while the server asks something for itself on the way.</summary>
    public virtual ReadOnlySpan<byte> ClientMethodName => MethodName;

    /// <summary>The target as sent, for logs.</summary>
    public abstract ReadOnlySpan<byte> RawTarget { get; }

    /// <summary>For example <c>HTTP/1.1</c>.</summary>
    public abstract ReadOnlySpan<byte> Protocol { get; }

    /// <summary>The first line exactly as received, for requests whose line was refused. It may be cut off or empty.</summary>
    public virtual ReadOnlySpan<byte> RawRequestLine => default;

    /// <summary>The path and query as sent, always starting with a slash.</summary>
    public abstract ReadOnlySpan<byte> PathAndQuery { get; }

    /// <summary>The host without its port, or empty.</summary>
    public abstract ReadOnlySpan<byte> Host { get; }

    /// <summary>Whether the client used TLS.</summary>
    public virtual bool IsSecure => Tls is not null;

    /// <summary>Facts about the TLS connection, or null without TLS.</summary>
    public ITlsConnection? Tls { get; protected set; }

    /// <summary>The body length, or -1 when it is not known in advance or there is no body.</summary>
    public abstract long RequestContentLength { get; }

    public abstract bool HasRequestBody { get; }

    /// <summary>Bytes received for this request so far, head included.</summary>
    public abstract long RequestLength { get; }

    /// <summary>
    /// The client. Behind a trusted proxy it is the address that the proxy reported, otherwise the
    /// same as <see cref="Peer"/>.
    /// </summary>
    public ClientAddress Client { get; private set; }

    /// <summary>The other end of the connection.</summary>
    public ClientAddress Peer { get; private set; }

    /// <summary>Whether <c>set_real_ip_from</c> names the other end of the connection, so that its headers about the client can be believed.</summary>
    public bool IsPeerTrusted { get; private set; }

    /// <summary>What a trusted load balancer said when it opened the connection, or null.</summary>
    public ProxyPreface? Preface { get; protected set; }

    public ClientAddress Local { get; protected set; }

    public long ConnectionId { get; protected set; }

    /// <summary>The number of this request on its connection, starting at 1.</summary>
    public int ConnectionRequests { get; protected set; }

    /// <summary>Whether more requests had already arrived when this one was read.</summary>
    public bool IsPipelined { get; protected set; }

    public long StartTimestamp { get; private set; }

    public TimeSpan Elapsed => Stopwatch.GetElapsedTime(StartTimestamp);

    /// <summary>The path, decoded and normalised. Every decision about a request uses this form.</summary>
    public ReadOnlySpan<byte> Path => _pathIsRaw ? RawPath : _path.AsSpan(0, _pathLength);

    /// <summary>The query without its question mark, not decoded.</summary>
    public ReadOnlySpan<byte> Query
    {
        get
        {
            if (!_queryIsRaw)
            {
                return _query.Span;
            }

            int mark = PathAndQuery.IndexOf((byte)'?');
            return mark < 0 ? default : PathAndQuery[(mark + 1)..];
        }
    }

    /// <summary>Whether the path was changed by a rewrite or an internal redirect.</summary>
    public bool IsInternal { get; private set; }

    /// <summary>Whether <see cref="Path"/> is still the one that <see cref="Location"/> was chosen for.</summary>
    public bool IsPathOfLocation { get; internal set; }

    /// <summary>Whether the path as sent means the same as <see cref="Path"/> to every server, so that it can be passed on unchanged.</summary>
    public bool IsRawPathExact => !IsInternal && (_pathIsRaw || PathNormalizer.IsOnlyEncoded(RawPath, Path));

    /// <summary>The named location that an internal redirect chose, until it is entered.</summary>
    public string? NamedLocation { get; internal set; }

    /// <summary>A random number for finding one request in several logs.</summary>
    public UInt128 RequestId
    {
        get
        {
            if (_requestId == UInt128.Zero)
            {
                Span<byte> bytes = stackalloc byte[16];
                RandomNumberGenerator.Fill(bytes);
                _requestId = System.Buffers.Binary.BinaryPrimitives.ReadUInt128BigEndian(bytes);
            }

            return _requestId;
        }
    }

    public ServerSettings Server { get; set; } = null!;

    public LocationSettings Location { get; set; } = null!;

    /// <summary>What <c>limit_req</c> decided.</summary>
    public LimitStatus RateLimit { get; set; }

    /// <summary>What <c>limit_conn</c> decided.</summary>
    public LimitStatus ConnectionLimit { get; set; }

    /// <summary>What <c>quota</c> has counted.</summary>
    public QuotaState Quota { get; set; }

    /// <summary>Steps that happen once for each request, even if it is redirected inside the server.</summary>
    public RequestSteps Steps { get; set; }

    /// <summary>
    /// Who sent the request, or empty. Set only after a password, key or token was checked, so that
    /// limits and logs can rely on it.
    /// </summary>
    public ReadOnlyMemory<byte> User { get; set; }

    /// <summary>What the check of a key or token found out, for variables.</summary>
    public object? Credentials { get; set; }

    /// <summary>Whether the server itself asks this, for example to find out if the client may go on.</summary>
    public virtual bool IsSubRequest => false;

    /// <summary>What handlers may use besides the request itself.</summary>
    public HttpServices Services { get; protected set; } = null!;

    private ReadOnlySpan<byte> RawPath
    {
        get
        {
            ReadOnlySpan<byte> all = PathAndQuery;
            int mark = all.IndexOf((byte)'?');
            return mark < 0 ? all : all[..mark];
        }
    }

    /// <summary>The first header with this name. An absent header gives false; an empty one gives true.</summary>
    public abstract bool TryGetHeader(KnownHeader name, out ReadOnlySpan<byte> value);

    /// <summary>The first header with this name, ignoring case.</summary>
    public abstract bool TryGetHeader(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value);

    /// <summary>Reads part of the request body. Zero means the end.</summary>
    /// <exception cref="HttpFailure">The body is malformed, too large or did not arrive in time.</exception>
    public ValueTask<int> ReadBodyAsync(Memory<byte> buffer) => BodyTap is { } tap ? TapAsync(tap, buffer) : ReadBodyCoreAsync(buffer);

    protected abstract ValueTask<int> ReadBodyCoreAsync(Memory<byte> buffer);

    /// <summary>Sees every part of the body that a handler reads.</summary>
    public IBodyTap? BodyTap { get; set; }

    private async ValueTask<int> TapAsync(IBodyTap tap, Memory<byte> buffer)
    {
        int count = await ReadBodyCoreAsync(buffer).ConfigureAwait(false);
        tap.OnBody(this, buffer.Span[..count]);
        return count;
    }

    /// <summary>The number of header lines, for going through all of them with <see cref="GetRequestHeader"/>.</summary>
    public virtual int RequestHeaderCount => 0;

    public virtual RequestHeader GetRequestHeader(int index) => throw new ArgumentOutOfRangeException(nameof(index));

    /// <summary>Whether the client's Connection header names this header, so that it must not be passed on.</summary>
    public virtual bool IsConnectionHeader(ReadOnlySpan<byte> name) => false;

    /// <summary>Whether the client asks to change to the protocol in its Upgrade header.</summary>
    public virtual bool WantsUpgrade => false;

    /// <summary>
    /// Whether the client has certainly gone away. It may be called from any thread, but only while
    /// a handler is at work and is not reading or writing.
    /// </summary>
    public virtual bool IsClientGone => false;

    /// <summary>Whether a handler may read the request body in one flow while it writes the response in another.</summary>
    public virtual bool CanReadWhileWriting => false;

    /// <summary>Whether <see cref="ReadBodyAsync"/> has a result without waiting. Protocols that do not know say yes.</summary>
    public virtual bool IsBodyReady => true;

    /// <summary>
    /// Set for calls that go on in both directions for as long as they like. The client may then be
    /// silent between two parts of the body, so whoever sets this needs a time limit of its own.
    /// </summary>
    public bool IsBodyUntimed { get; set; }

    /// <summary>Lets a read in progress, and every later one, return zero.</summary>
    public virtual void StopReadingBody()
    {
    }

    /// <summary>
    /// Sends the prepared head with status 101 and hands over the connection. It ends when the
    /// handler returns.
    /// </summary>
    /// <exception cref="HttpFailure">The client is gone.</exception>
    public virtual ValueTask<IClientTunnel> UpgradeAsync() => throw new HttpFailure(501, "the protocol cannot be changed on this connection");

    /// <summary>Whether an error page replaced the method, so that the request's body does not belong to it any more.</summary>
    public bool IsMethodReplaced { get; private set; }

    /// <summary>What the proxy keeps about this request, until the request is logged.</summary>
    public object? ProxyState { get; set; }

    /// <summary>Marks the other end of the connection as a trusted proxy.</summary>
    /// <param name="client">The client it reported, or null if it did not.</param>
    internal void TrustPeer(ClientAddress? client)
    {
        IsPeerTrusted = true;
        Client = client ?? Client;
    }

    // --- Values and redirects ---

    /// <summary>Continues with another path in the same server, and forgets the prepared response.</summary>
    /// <param name="path">The new path, decoded. It is normalised here, whatever it was made from.</param>
    /// <param name="query">The new query. It must stay unchanged until the request ends.</param>
    /// <returns>What the handler returns.</returns>
    public PhaseResult Redirect(ReadOnlySpan<byte> path, ReadOnlyMemory<byte> query)
    {
        Rewrite(path, query);
        ClearResponse();
        return PhaseResult.Restart;
    }

    /// <summary>Continues in a named location with the same path, and forgets the prepared response.</summary>
    public PhaseResult RedirectTo(string namedLocation)
    {
        CountRedirect();
        ClearResponse();
        NamedLocation = namedLocation;
        return PhaseResult.Restart;
    }

    /// <summary>Changes the path and query.</summary>
    public void Rewrite(ReadOnlySpan<byte> path, ReadOnlyMemory<byte> query)
    {
        CountRedirect();

        // Into the other array, because the source may be the current path.
        if (_otherPath.Length < path.Length)
        {
            _otherPath = new byte[Math.Max(path.Length, 256)];
        }

        byte[] target = _otherPath;
        if (!PathNormalizer.TryNormalizeDecoded(path, target, out int length))
        {
            throw new HttpFailure(400, "a rewritten path is not valid");
        }

        _otherPath = _path;
        _path = target;
        _pathLength = length;
        _pathIsRaw = false;
        SetQuery(query);
    }

    public void SetQuery(ReadOnlyMemory<byte> query)
    {
        if (!query.IsEmpty && query.Span.ContainsAnyInRange((byte)0, (byte)0x20))
        {
            throw new HttpFailure(400, "a rewritten query is not valid");
        }

        _query = query;
        _queryIsRaw = false;
    }

    /// <summary>The query as memory that stays valid until the request ends.</summary>
    public ReadOnlyMemory<byte> KeepQuery() => _queryIsRaw ? Store(Query) : _query;

    /// <summary>Copies bytes to memory that stays valid until the request ends.</summary>
    public ReadOnlyMemory<byte> Store(ReadOnlySpan<byte> value)
    {
        EnsureStored(value.Length);
        value.CopyTo(_stored.AsSpan(_storedLength));
        var result = new ReadOnlyMemory<byte>(_stored, _storedLength, value.Length);
        _storedLength += value.Length;
        return result;
    }

    /// <summary>Sets a variable that was declared with <see cref="HttpVariables.Declare"/>.</summary>
    public void SetVariable(int index, ReadOnlySpan<byte> value)
    {
        if (index >= _variables.Length)
        {
            Array.Resize(ref _variables, Math.Max(Server.VariableCount, index + 1));
        }

        ReadOnlyMemory<byte> kept = Store(value);

        // One is added so that an entry of zeros means "not set".
        _variables[index] = (_storedLength - kept.Length + 1, kept.Length);
    }

    /// <summary>Remembers work that must happen when the request has ended, however it ends.</summary>
    public void AddCleanup(IRequestCleanup cleanup) => _cleanups.Add(cleanup);

    internal bool WriteVariable(int index, ref ByteWriter writer)
    {
        if (index >= _variables.Length || _variables[index].Start == 0)
        {
            return false;
        }

        writer.Append(_stored.AsSpan(_variables[index].Start - 1, _variables[index].Length));
        return true;
    }

    internal bool WriteCapture(int index, ref ByteWriter writer)
    {
        if (index >= _captureCount)
        {
            return false;
        }

        writer.Append(_stored.AsSpan(_captures[index].Start, _captures[index].Length));
        return true;
    }

    /// <summary>Takes over who and where the client is, and the values of variables.</summary>
    protected void ContinueFrom(HttpExchange parent)
    {
        ArgumentNullException.ThrowIfNull(parent);
        Client = parent.Client;
        Peer = parent.Peer;
        IsPeerTrusted = parent.IsPeerTrusted;
        Preface = parent.Preface;
        Local = parent.Local;
        ConnectionId = parent.ConnectionId;
        ConnectionRequests = parent.ConnectionRequests;
        _requestId = parent.RequestId;
        User = Store(parent.User.Span);
        Credentials = parent.Credentials;
        for (int i = 0; i < parent._variables.Length; i++)
        {
            (int start, int length) = parent._variables[i];
            if (start != 0)
            {
                SetVariable(i, parent._stored.AsSpan(start - 1, length));
            }
        }
    }

    internal void ClearCaptures() => _captureCount = 0;

    internal void SetCapture(int index, ReadOnlySpan<byte> value)
    {
        Store(value);
        _captures[index] = (_storedLength - value.Length, value.Length);
        _captureCount = index + 1;
    }

    internal bool EnterVariable() => ++_variableDepth <= MaxVariableDepth;

    internal void LeaveVariable() => _variableDepth--;

    internal ReadOnlyMemory<byte> Store(ValueTemplate template, UriEscaping escaping)
    {
        // Not directly into the free part: a variable may store values itself while it is worked
        // out, as a map does with the groups of its regular expression.
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(MaxStoredBytes);
        try
        {
            var writer = new ByteWriter(buffer);
            template.Write(this, ref writer, escaping);
            return writer.Truncated ? throw TooMuchStored() : Store(writer.Written);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>An error page, or what an application redirects to, is fetched with GET, whatever the request was.</summary>
    public void UseGet()
    {
        if (Method is not (HttpMethod.Get or HttpMethod.Head))
        {
            Method = HttpMethod.Get;
            IsMethodReplaced = true;
        }
    }

    private void EnsureStored(int free)
    {
        if (_stored.Length - _storedLength >= free)
        {
            return;
        }

        if (_storedLength + free > MaxStoredBytes)
        {
            throw TooMuchStored();
        }

        // Not Array.Resize on the old memory: values that were handed out keep pointing to it.
        byte[] larger = new byte[Math.Min(Math.Max(_storedLength + free, _stored.Length * 2), MaxStoredBytes)];
        _stored.AsSpan(0, _storedLength).CopyTo(larger);
        _stored = larger;
    }

    private static HttpFailure TooMuchStored() => new(500, "the values worked out for a request are too large");

    private void CountRedirect()
    {
        if (++_redirects > MaxRedirects)
        {
            throw new HttpFailure(500, "too many internal redirects");
        }

        IsInternal = true;
        IsPathOfLocation = false;
    }

    // --- Response ---

    /// <summary>When the content last changed, in seconds since 1970. It adds a header and answers conditional requests.</summary>
    public long? LastModified { get; set; }

    /// <summary>The entity tag with its quotes, or empty. It adds a header and answers conditional requests.</summary>
    public ReadOnlyMemory<byte> ETag { get; set; }

    /// <summary>Set this when the handler can send any part of the content.</summary>
    public bool AcceptsRanges { get; set; }

    /// <summary>The first byte to send. It is not zero only after a range was asked for and <see cref="AcceptsRanges"/> is set.</summary>
    public long RangeStart { get; internal set; }

    /// <summary>Changes the body while it is sent, for example compresses it.</summary>
    public IBodyEncoder? Encoder { get; set; }

    /// <summary>Whether the response is one of the pages in <see cref="ErrorPages"/>.</summary>
    public bool IsBuiltInPage { get; internal set; }

    /// <summary>Whether an <c>error_page</c> is being used, which happens once per request.</summary>
    internal bool InErrorPage { get; set; }

    /// <summary>Whether a handler or filter has already failed for this request.</summary>
    internal bool FailedOnce { get; set; }

    /// <summary>The status to answer with, whatever the handler sets. Zero means none.</summary>
    internal int StatusOverride { get; set; }

    /// <summary>Whether the connection is closed without an answer, as <c>return 444</c> does.</summary>
    public bool DropConnection { get; set; }

    /// <summary>Whether <see cref="PrepareHead"/> has run for this response.</summary>
    protected bool IsHeadPrepared { get; private set; }

    public int Status { get; set; }

    /// <summary>The Content-Type header, or empty to leave it out.</summary>
    public ReadOnlyMemory<byte> ContentType { get; set; }

    /// <summary>The body length, when a handler that writes in pieces knows it.</summary>
    public long? ContentLength { get; set; }

    /// <summary>When the response was made, in seconds since 1970, or null for now. Only for stored responses.</summary>
    public long? Date { get; set; }

    /// <summary>Whether a filter changes the body, so that its length cannot be told in an answer to HEAD.</summary>
    public bool IsLengthUnknown { get; set; }

    /// <summary>Whether the client's protocol has a place for lines after the body, and this server uses it.</summary>
    public virtual bool CanSendTrailers => false;

    /// <summary>Set before the body starts if <see cref="Trailers"/> will follow it.</summary>
    public bool HasTrailers { get; set; }

    /// <summary>Lines after the body, each as <c>name: value\r\n</c>. They must be valid.</summary>
    public ReadOnlyMemory<byte> Trailers { get; set; }

    /// <summary>The complete body, for responses that are already in memory.</summary>
    public ReadOnlyMemory<byte> Body { get; private set; }

    /// <summary>Whether the head was sent or queued. After that the status and headers cannot change.</summary>
    public bool HasStarted { get; protected set; }

    /// <summary>Whether the whole response was handed to the network. Known when the request is logged.</summary>
    public bool IsComplete { get; protected set; }

    /// <summary>Bytes sent to the client for this response, head included. Known when the request is logged.</summary>
    public long BytesSent { get; protected set; }

    /// <summary>Body bytes sent. Known when the request is logged.</summary>
    public long BodyBytesSent { get; protected set; }

    /// <summary>Headers added by handlers, each as <c>Name: value\r\n</c>.</summary>
    public ReadOnlySpan<byte> ResponseHeaders => _headers.AsSpan(0, _headerLength);

    /// <summary>Whether a response to this request may have a body.</summary>
    public bool ResponseHasBody => Method != HttpMethod.Head && Status is >= 200 and not 204 and not 304;

    /// <summary>
    /// Adds a response header. Length, framing, date and connection headers are written by the
    /// server itself and are refused here.
    /// </summary>
    public void AddHeader(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        if (HasStarted)
        {
            throw new InvalidOperationException("The response has already started.");
        }

        // The last defence against response splitting, whatever a handler was given.
        if (!HttpSyntax.IsToken(name) || !HttpSyntax.IsFieldValue(value))
        {
            throw new ArgumentException("A response header contains characters that are not allowed.");
        }

        if (KnownHeaders.Find(name) is KnownHeader.ContentLength or KnownHeader.TransferEncoding or KnownHeader.Connection)
        {
            throw new ArgumentException("This header is written by the server.");
        }

        int needed = _headerLength + name.Length + value.Length + 4;
        if (needed > MaxResponseHeaderBytes)
        {
            throw new HttpFailure(500, "the response headers are too large");
        }

        if (needed > _headers.Length)
        {
            Array.Resize(ref _headers, Math.Max(needed, _headers.Length * 2));
        }

        var writer = new ByteWriter(_headers.AsSpan(_headerLength));
        writer.Append(name);
        writer.Append(": "u8);
        writer.Append(value);
        writer.Append("\r\n"u8);
        _headerLength = needed;
    }

    /// <summary>Takes out every header with this name that a handler added.</summary>
    public void RemoveHeader(ReadOnlySpan<byte> name)
    {
        int position = 0;
        while (position < _headerLength)
        {
            Span<byte> rest = _headers.AsSpan(position, _headerLength - position);
            int length = rest.IndexOf("\r\n"u8) + 2;
            if (length > name.Length && rest[name.Length] == ':' && System.Text.Ascii.EqualsIgnoreCase(rest[..name.Length], name))
            {
                rest[length..].CopyTo(rest);
                _headerLength -= length;
            }
            else
            {
                position += length;
            }
        }
    }

    /// <summary>Sets a complete response. The memory must stay unchanged until the request ends.</summary>
    public void SetResponse(int status, ReadOnlyMemory<byte> contentType, ReadOnlyMemory<byte> body)
    {
        Status = status;
        ContentType = contentType;
        Body = body;
        IsBuiltInPage = false;
    }

    /// <summary>Drops the prepared response, so that another can take its place. It must not have started.</summary>
    public void ClearResponse()
    {
        if (HasStarted)
        {
            throw new InvalidOperationException("The response has already started.");
        }

        Status = 0;
        ContentType = default;
        ContentLength = null;
        Date = null;
        IsLengthUnknown = false;
        HasTrailers = false;
        Trailers = default;
        Body = default;
        _headerLength = 0;
        LastModified = null;
        ETag = default;
        AcceptsRanges = false;
        RangeStart = 0;
        Encoder?.Dispose();
        Encoder = null;
        IsBuiltInPage = false;
        IsHeadPrepared = false;
    }

    /// <summary>Finds a header that a handler added.</summary>
    public bool TryGetResponseHeader(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        value = default;
        if (System.Text.Ascii.EqualsIgnoreCase(name, "content-type"u8))
        {
            value = ContentType.Span;
            return !value.IsEmpty;
        }

        ReadOnlySpan<byte> rest = ResponseHeaders;
        while (!rest.IsEmpty)
        {
            int end = rest.IndexOf("\r\n"u8);
            ReadOnlySpan<byte> line = rest[..end];
            if (line.Length > name.Length && line[name.Length] == ':' && System.Text.Ascii.EqualsIgnoreCase(line[..name.Length], name))
            {
                value = line[(name.Length + 2)..];
                return true;
            }

            rest = rest[(end + 2)..];
        }

        return false;
    }

    /// <summary>
    /// Finishes the status and headers before they are sent: conditional requests, ranges, and what
    /// features add. A handler that knows its content may call it early, to learn from
    /// <see cref="ResponseHasBody"/> and <see cref="ContentLength"/> what is left to send.
    /// </summary>
    public void PrepareHead()
    {
        if (IsHeadPrepared || HasStarted)
        {
            return;
        }

        IsHeadPrepared = true;
        if (StatusOverride != 0 && Status != StatusOverride)
        {
            if (IsBuiltInPage)
            {
                ErrorPages.Set(this, StatusOverride);
                IsHeadPrepared = true;
            }

            Status = StatusOverride;
        }

        Conditional.Apply(this);
        IsHeadPrepared = true;
        foreach (IHeadFilter filter in Location?.HeadFilters ?? [])
        {
            filter.OnHead(this);
        }
    }

    /// <summary>Skips every filter, for an answer after a filter itself has failed.</summary>
    internal void SkipFilters() => IsHeadPrepared = true;

    /// <summary>
    /// Sends part of the response body, and the head before the first part. Without a
    /// <see cref="ContentLength"/> the framing is chosen by the protocol. Waits while the client is slow.
    /// </summary>
    public ValueTask WriteAsync(ReadOnlyMemory<byte> data)
    {
        if (Status == 0)
        {
            Status = 200;
        }

        PrepareHead();
        return Encoder is null || !ResponseHasBody ? SendAsync(data) : EncodeAsync(data, last: false);
    }

    /// <summary>Whether <see cref="SendFileAsync"/> can do something for this response. Ask after <see cref="PrepareHead"/>.</summary>
    public bool CanSendFiles => Encoder is null && ResponseHasBody && ContentLength is not null && ConnectionSendsFiles;

    /// <summary>
    /// Sends part of the body straight from a file, and the head before the first part. It never
    /// waits for the client: the result says how many bytes of the file were taken. After fewer than
    /// were asked for, send the next piece with <see cref="WriteAsync"/>, which waits.
    /// </summary>
    /// <exception cref="HttpFailure">The client is gone.</exception>
    public virtual ValueTask<int> SendFileAsync(SafeFileHandle file, long position, int count) => new(0);

    /// <summary>Whether the connection can send files without copying them.</summary>
    protected virtual bool ConnectionSendsFiles => false;

    /// <summary>
    /// Sends the rest of the response now. The handler can then do more work that the client does
    /// not wait for. The response cannot be changed any more.
    /// </summary>
    /// <exception cref="HttpFailure">The client is gone.</exception>
    public virtual ValueTask EndAsync() => WriteAsync(default);

    /// <summary>Sends what an encoder still holds. The connection calls it after the handlers.</summary>
    protected ValueTask FinishEncodingAsync(ReadOnlyMemory<byte> data) => EncodeAsync(data, last: true);

    /// <summary>Sends bytes as they are.</summary>
    protected abstract ValueTask SendAsync(ReadOnlyMemory<byte> data);

    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask EncodeAsync(ReadOnlyMemory<byte> data, bool last)
    {
        do
        {
            // Small steps keep the encoded output small enough for the connection's buffer.
            ReadOnlyMemory<byte> part = data[..Math.Min(data.Length, 16 * 1024)];
            data = data[part.Length..];
            ReadOnlyMemory<byte> encoded = Encoder!.Encode(part, last && data.IsEmpty);
            if (!encoded.IsEmpty)
            {
                await SendAsync(encoded).ConfigureAwait(false);
            }
        }
        while (!data.IsEmpty);
    }

    // --- For connection code ---

    /// <summary>Prepares the object for a new request.</summary>
    /// <param name="peer">The other end of the connection.</param>
    protected void Begin(ClientAddress peer = default)
    {
        Peer = peer;
        Client = peer;
        IsPeerTrusted = false;
        IsMethodReplaced = false;
        StartTimestamp = Stopwatch.GetTimestamp();
        Method = HttpMethod.Other;
        ConnectionRequests = 0;
        IsPipelined = false;
        HasStarted = false;
        IsComplete = false;
        BytesSent = 0;
        BodyBytesSent = 0;
        ClearResponse();
        _query = default;
        _queryIsRaw = true;
        _storedLength = 0;
        _captureCount = 0;
        Array.Clear(_variables);
        _variableDepth = 0;
        _redirects = 0;
        IsInternal = false;
        NamedLocation = null;
        RateLimit = LimitStatus.None;
        ConnectionLimit = LimitStatus.None;
        Quota = default;
        Steps = default;
        User = default;
        Credentials = null;
        BodyTap = null;
        InErrorPage = false;
        FailedOnce = false;
        StatusOverride = 0;
        DropConnection = false;
        IsBodyUntimed = false;
        _pathLength = 0;
        _pathIsRaw = false;
        _requestId = UInt128.Zero;
        Server = null!;
        Location = null!;
    }

    /// <summary>Runs the work that <see cref="AddCleanup"/> collected. Call it once, when the request has ended.</summary>
    protected void RunCleanups()
    {
        foreach (IRequestCleanup cleanup in _cleanups)
        {
            cleanup.RequestEnded(this);
        }

        _cleanups.Clear();
        ProxyState = null;
        BodyTap = null;
        Credentials = null;
        Encoder?.Dispose();
        Encoder = null;
    }

    /// <summary>Call this before the object is pooled, so that one unusual request does not leave it large.</summary>
    protected void TrimBuffers()
    {
        if (_stored.Length > 4096)
        {
            _stored = [];
            _storedLength = 0;
        }

        if (_headers.Length > 4096)
        {
            _headers = new byte[512];
            _headerLength = 0;
        }

        if (_path.Length > 4096)
        {
            _path = [];
            _pathLength = 0;
        }

        if (_otherPath.Length > 4096)
        {
            _otherPath = [];
        }
    }

    /// <summary>Works out <see cref="Path"/>. Returns false if the path must be refused.</summary>
    protected internal bool NormalizePath()
    {
        ReadOnlySpan<byte> raw = RawPath;
        _pathIsRaw = PathNormalizer.IsNormal(raw);
        if (_pathIsRaw)
        {
            return true;
        }

        if (_path.Length < raw.Length)
        {
            _path = new byte[Math.Max(raw.Length, 256)];
        }

        return PathNormalizer.TryNormalize(raw, _path, out _pathLength);
    }
}
