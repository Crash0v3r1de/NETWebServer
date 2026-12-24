using System.Diagnostics;
using System.Security.Cryptography;
using NETWebServer.Core;
using NETWebServer.Net;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Http;

/// <summary>A request that cannot be served. Handlers may throw it before or after the response has started.</summary>
public sealed class HttpFailure(int status, string reason) : Exception(reason)
{
    public int Status { get; } = status;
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

    private byte[] _path = [];
    private byte[] _headers = new byte[512];
    private int _headerLength;
    private int _pathLength;
    private bool _pathIsRaw;
    private UInt128 _requestId;

    // --- Request ---

    public HttpMethod Method { get; protected set; }

    /// <summary>The method as sent.</summary>
    public abstract ReadOnlySpan<byte> MethodName { get; }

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
    public abstract bool IsSecure { get; }

    /// <summary>The body length, or -1 when it is not known in advance or there is no body.</summary>
    public abstract long RequestContentLength { get; }

    public abstract bool HasRequestBody { get; }

    /// <summary>Bytes received for this request so far, head included.</summary>
    public abstract long RequestLength { get; }

    public ClientAddress Client { get; protected set; }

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
            int mark = PathAndQuery.IndexOf((byte)'?');
            return mark < 0 ? default : PathAndQuery[(mark + 1)..];
        }
    }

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
    public abstract ValueTask<int> ReadBodyAsync(Memory<byte> buffer);

    // --- Response ---

    public int Status { get; set; }

    /// <summary>The Content-Type header, or empty to leave it out.</summary>
    public ReadOnlyMemory<byte> ContentType { get; set; }

    /// <summary>The body length, when a handler that writes in pieces knows it.</summary>
    public long? ContentLength { get; set; }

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

    /// <summary>Sets a complete response. The memory must stay unchanged until the request ends.</summary>
    public void SetResponse(int status, ReadOnlyMemory<byte> contentType, ReadOnlyMemory<byte> body)
    {
        Status = status;
        ContentType = contentType;
        Body = body;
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
        Body = default;
        _headerLength = 0;
    }

    /// <summary>
    /// Sends part of the response body, and the head before the first part. Without a
    /// <see cref="ContentLength"/> the framing is chosen by the protocol. Waits while the client is slow.
    /// </summary>
    public abstract ValueTask WriteAsync(ReadOnlyMemory<byte> data);

    // --- For connection code ---

    /// <summary>Prepares the object for a new request.</summary>
    protected void Begin()
    {
        StartTimestamp = Stopwatch.GetTimestamp();
        Method = HttpMethod.Other;
        ConnectionRequests = 0;
        IsPipelined = false;
        HasStarted = false;
        IsComplete = false;
        BytesSent = 0;
        BodyBytesSent = 0;
        ClearResponse();
        _pathLength = 0;
        _pathIsRaw = false;
        _requestId = UInt128.Zero;
        Server = null!;
        Location = null!;
    }

    /// <summary>Call this before the object is pooled, so that one unusual request does not leave it large.</summary>
    protected void TrimBuffers()
    {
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
