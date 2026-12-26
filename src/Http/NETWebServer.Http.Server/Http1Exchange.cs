using System.Text;
using Microsoft.Win32.SafeHandles;
using NETWebServer.Core;
using NETWebServer.Net;
using NETWebServer.Net.Tls;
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

    /// <summary>Bytes received for the body that are not data: chunk sizes, line ends and trailers.</summary>
    public long BodyFraming { get; set; }

    public long BodyStartedAt { get; set; }

    public bool BodyDone { get; set; }

    /// <summary>The client waits for "100 Continue" before it sends the body.</summary>
    public bool OwesContinue { get; set; }

    public bool KeepAlive { get; set; }

    /// <summary>Whether the response changes the protocol.</summary>
    public bool IsUpgrade { get; private set; }

    /// <summary>Whether the response body is sent in chunks.</summary>
    public bool ChunkedResponse { get; set; }

    /// <summary>Where the response starts in all the bytes of the connection.</summary>
    public long ResponseStart { get; set; }

    /// <summary>Whether the whole response was produced. It may still fail to be sent.</summary>
    public bool Completed { get; set; }

    /// <summary>Whether a handler has completed the response itself.</summary>
    public bool IsEnded { get; set; }

    /// <summary>The next request in line for the log.</summary>
    public Http1Exchange? NextAnswered { get; set; }

    /// <summary>Body bytes passed on for sending. What was sent is known only at the end.</summary>
    public long BodyBytesQueued { get; private set; }

    private long FramingQueued { get; set; }

    private long HeadQueued { get; set; }

    public override ReadOnlySpan<byte> MethodName => _parser.MethodName.In(Head);

    public override ReadOnlySpan<byte> RawTarget => _parser.Target.In(Head);

    /// <summary>Empty when the request line was refused, because the version is not known then.</summary>
    public override ReadOnlySpan<byte> Protocol => _parser.MethodName.Length == 0 ? default
        : _parser.MinorVersion == 0 ? "HTTP/1.0"u8 : "HTTP/1.1"u8;

    public override ReadOnlySpan<byte> RawRequestLine
    {
        get
        {
            ReadOnlySpan<byte> line = Head.StartsWith("\r\n"u8) ? Head[2..] : Head;
            int end = line.IndexOf((byte)'\n');
            line = end < 0 ? line : line[..end];
            return line.EndsWith("\r"u8) ? line[..^1] : line;
        }
    }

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

    public override long RequestContentLength => _parser.ContentLength;

    public override bool HasRequestBody => _parser.HasBody;

    /// <summary>What was read for this request. A body that no handler wanted may not have been read.</summary>
    public override long RequestLength => _parser.Examined + BodyReceived + BodyFraming;

    public void Begin(Http1Connection connection, HttpServices services, Transport transport, long connectionId, int number, bool pipelined, ProxyPreface? preface)
    {
        Begin(transport.Client);
        Preface = preface;
        IsUpgrade = false;
        _parser.Reset();
        _connection = connection;
        Services = services;
        _head = default;
        HeadLease = default;
        BodyReceived = 0;
        BodyFraming = 0;
        ResponseStart = 0;
        Completed = false;
        IsEnded = false;
        BodyBytesQueued = 0;
        FramingQueued = 0;
        HeadQueued = 0;
        BodyRemaining = 0;
        BodyStartedAt = 0;
        BodyDone = true;
        OwesContinue = false;
        KeepAlive = false;
        ChunkedResponse = false;
        Tls = transport as TlsTransport;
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

    /// <summary>A refused request may have a known method. An answer to HEAD must not have a body.</summary>
    public void MethodKnown() => Method = _parser.Method;

    /// <summary>Called once the head is accepted.</summary>
    public void HeadDone()
    {
        MethodKnown();
        BodyDone = !_parser.HasBody;
        BodyRemaining = Math.Max(_parser.ContentLength, 0);
        OwesContinue = _parser.ExpectsContinue && !BodyDone;
        Chunks = new ChunkedDecoder();
    }

    /// <summary>Drops every reference, so that a pooled object keeps nothing alive.</summary>
    public void Release()
    {
        RunCleanups();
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

    public override int RequestHeaderCount => _parser.Headers.Length;

    public override RequestHeader GetRequestHeader(int index)
    {
        HeaderField field = _parser.Headers[index];
        return new RequestHeader(field.Name.In(Head), field.Value.In(Head), field.Known);
    }

    public override bool IsConnectionHeader(ReadOnlySpan<byte> name) => _parser.IsNamedByConnection(Head, name);

    public override bool WantsUpgrade => _parser.WantsUpgrade && _parser.MinorVersion == 1;

    public override bool IsClientGone => _connection?.IsClientGone == true;

    public override ValueTask<IClientTunnel> UpgradeAsync()
    {
        IsUpgrade = true;
        KeepAlive = false;
        return _connection!.UpgradeAsync(this);
    }

    protected override ValueTask<int> ReadBodyCoreAsync(Memory<byte> buffer) => _connection!.ReadBodyAsync(this, buffer);

    public override ValueTask EndAsync() => _connection!.EndAsync(this);

    protected override ValueTask SendAsync(ReadOnlyMemory<byte> data) => _connection!.WriteAsync(this, data);

    protected override bool ConnectionSendsFiles => _connection!.SendsFiles;

    public override ValueTask<int> SendFileAsync(SafeFileHandle file, long position, int count) => _connection!.SendFileAsync(this, file, position, count);

    /// <summary>Sends the prepared body and the end of an encoded response.</summary>
    public ValueTask FinishBodyAsync(ReadOnlyMemory<byte> data) => FinishEncodingAsync(data);

    public void MarkStarted() => HasStarted = true;

    public void CountQueued(int head, long body, int framing = 0)
    {
        HeadQueued += head;
        BodyBytesQueued += body;
        FramingQueued += framing;
    }

    /// <summary>
    /// Makes status and byte counts say what really happened. "Sent" means accepted by the operating
    /// system for sending; no server can know what the client's program read.
    /// </summary>
    /// <param name="sentTotal">All bytes of the connection that were accepted.</param>
    /// <param name="sendFailed">Whether sending failed, usually because the client is gone.</param>
    public void Settle(long sentTotal, bool sendFailed)
    {
        long queued = HeadQueued + BodyBytesQueued + FramingQueued;
        BytesSent = queued == 0 ? 0 : Math.Clamp(sentTotal - ResponseStart, 0, queued);
        IsComplete = Completed && BytesSent == queued;

        // After a cut the framing before it is not known exactly; the count is never too high.
        BodyBytesSent = BytesSent == queued
            ? BodyBytesQueued
            : Math.Clamp(BytesSent - HeadQueued - FramingQueued, 0, BodyBytesQueued);
        if (BytesSent == 0 && Status != 408 && !DropConnection)
        {
            // No answer left the server, so the entry must not claim one. 499 is nginx's code for a
            // client that closed the connection first.
            Status = sendFailed ? 499 : 503;
        }
    }
}
