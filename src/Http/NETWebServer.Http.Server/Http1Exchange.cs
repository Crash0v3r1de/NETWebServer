using System.Text;
using NETWebServer.Core;
using NETWebServer.Net;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Http.Server;

/// <summary>An HTTP/1.x request and response. The connection does the reading and writing.</summary>
internal sealed class Http1Exchange(int maxHeaders) : HttpExchange
{
    private readonly Http1RequestParser _parser = new(maxHeaders);
    private Http1Connection? _connection;

    // Where the head is. It is read only through the lease, which refuses a buffer that was given
    // back. Another client's data may be in it by then, and must never reach a handler or a log.
    private BufferLease _head;
    private int _headStart;
    private int _headLength;

    // Body state, used by the connection. A mutable struct, so it must be a field.
    public ChunkedDecoder Chunks;

    public Http1RequestParser Parser => _parser;

    private ReadOnlySpan<byte> Head => _head.Span.Slice(_headStart, _headLength);

    /// <summary>The buffer that holds the head, once the connection reads the body into another one.</summary>
    public BufferLease HeadLease { get; set; }

    /// <summary>Body bytes still expected, for a body of known length.</summary>
    public long BodyRemaining { get; set; }

    public long BodyReceived { get; set; }

    public long BodyStartedAt { get; set; }

    public bool BodyDone { get; set; }

    /// <summary>The client waits for "100 Continue" before it sends the body.</summary>
    public bool OwesContinue { get; set; }

    public bool KeepAlive { get; set; }

    /// <summary>Whether the response body is sent in chunks.</summary>
    public bool ChunkedResponse { get; set; }

    public override ReadOnlySpan<byte> MethodName => _parser.MethodName.In(Head);

    public override ReadOnlySpan<byte> RawTarget => _parser.Target.In(Head);

    public override ReadOnlySpan<byte> Protocol => _parser.MinorVersion == 0 ? "HTTP/1.0"u8 : "HTTP/1.1"u8;

    public override ReadOnlySpan<byte> PathAndQuery
    {
        get
        {
            ReadOnlySpan<byte> value = _parser.PathAndQuery.In(Head);
            return value.IsEmpty && _parser.Form == TargetForm.Absolute ? "/"u8 : value;
        }
    }

    public override ReadOnlySpan<byte> Host
    {
        get
        {
            ReadOnlySpan<byte> host = _parser.Host.In(Head);
            int colon = host.LastIndexOf((byte)':');
            return colon < 0 || host[^1] == ']' ? host : host[..colon];
        }
    }

    public override bool IsSecure => false;

    public override long RequestContentLength => _parser.ContentLength;

    public override bool HasRequestBody => _parser.HasBody;

    public override long RequestLength => _parser.Consumed + BodyReceived;

    public void Begin(Http1Connection connection, Transport transport, long connectionId, int number, bool pipelined)
    {
        Begin();
        _parser.Reset();
        _connection = connection;
        _head = default;
        HeadLease = default;
        BodyReceived = 0;
        BodyRemaining = 0;
        BodyStartedAt = 0;
        BodyDone = true;
        OwesContinue = false;
        KeepAlive = false;
        ChunkedResponse = false;
        Client = transport.Client;
        Local = transport.Local;
        ConnectionId = connectionId;
        ConnectionRequests = number;
        IsPipelined = pipelined;
    }

    /// <summary>Parses what was received so far, which is at <paramref name="start"/> in the buffer.</summary>
    public ParseStatus Parse(BufferLease buffer, int start, int length, int maxHeadBytes)
    {
        HeadMoved(buffer, start, length);
        return _parser.Parse(Head, maxHeadBytes);
    }

    /// <summary>The bytes received so far are now in another place.</summary>
    public void HeadMoved(BufferLease buffer, int start, int length)
    {
        _head = buffer;
        _headStart = start;
        _headLength = length;
    }

    /// <summary>Called once the head is accepted.</summary>
    public void HeadDone()
    {
        Method = _parser.Method;
        BodyDone = !_parser.HasBody;
        BodyRemaining = Math.Max(_parser.ContentLength, 0);
        OwesContinue = _parser.ExpectsContinue && !BodyDone;
        Chunks = new ChunkedDecoder();
    }

    /// <summary>Drops every reference, so that a pooled object keeps nothing alive.</summary>
    public void Release()
    {
        _connection = null;
        _head = default;
        Location = null!;
        Server = null!;
        TrimBuffers();
    }

    public override bool TryGetHeader(KnownHeader name, out ReadOnlySpan<byte> value)
    {
        foreach (ref readonly HeaderField field in _parser.Headers)
        {
            if (field.Known == name)
            {
                value = field.Value.In(Head);
                return true;
            }
        }

        value = default;
        return false;
    }

    public override bool TryGetHeader(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        foreach (ref readonly HeaderField field in _parser.Headers)
        {
            if (field.Name.Length == name.Length && Ascii.EqualsIgnoreCase(field.Name.In(Head), name))
            {
                value = field.Value.In(Head);
                return true;
            }
        }

        value = default;
        return false;
    }

    public override ValueTask<int> ReadBodyAsync(Memory<byte> buffer) => _connection!.ReadBodyAsync(this, buffer);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> data) => _connection!.WriteAsync(this, data);

    public void MarkStarted() => HasStarted = true;

    public void CountSent(int head, long body, int framing = 0)
    {
        BytesSent += head + body + framing;
        BodyBytesSent += body;
    }
}
