using System.Runtime.CompilerServices;
using NETWebServer.Net;
using NETWebServer.Net.Tls;
using NETWebServer.Platform;
using NETWebServer.Protocols.Http1;
using NETWebServer.Protocols.Http2;

namespace NETWebServer.Http.Server;

/// <summary>
/// A request and response on one stream. The handler's flow uses it like any other exchange. The
/// fields in the first group belong to the session and are used only inside its lock.
/// </summary>
internal sealed class Http2Exchange : HttpExchange
{
    private readonly Action _run;
    private readonly PromptWork _turn = new();
    private Http2Session? _session;

    public Http2Exchange(int maxHeaders)
    {
        Head = new Http2RequestHead(maxHeaders);
        _run = () => _ = _session!.RunStreamAsync(this);
    }

    // --- For the session ---

    public int StreamId;

    /// <summary>What the client allows to be sent. A change of its settings can make this negative.</summary>
    public long SendWindow;

    /// <summary>What the client may still send, and what the handler has read since the client was last told.</summary>
    public int ReceiveWindow;
    public int Unacknowledged;

    /// <summary>The client has sent everything.</summary>
    public bool RemoteEnded;

    /// <summary>The end of the response is in the output buffer or was sent.</summary>
    public bool LocalEnded;

    /// <summary>The stream was reset, or the connection is gone.</summary>
    public bool IsGone;

    /// <summary>The handler is done with the exchange.</summary>
    public bool IsHandlerDone;

    // What waits to be sent, in this order.
    public bool HeadPending;
    public ReadOnlyMemory<byte> DataPending;
    public bool EndPending;

    /// <summary>What was copied into the output buffer that is now being sent.</summary>
    public bool InBatch;
    public int BatchHead;
    public long BatchBody;
    public int BatchFraming;

    public byte Urgency;
    public bool IsIncremental;
    public bool HasPriority;
    public long LastServed;

    public long WriteDeadline;
    public long WriteProgress;
    public long ReadDeadline;
    public bool ReadTimedOut;
    public bool IsReadingStopped;
    public long BodyReceived;

    public readonly ReceivedData Input = new();
    public readonly Signal Written = new();
    public readonly Signal Readable = new();

    /// <summary>Whether something can be put into the output buffer now.</summary>
    public bool IsSendable(long connectionWindow) =>
        HeadPending || (DataPending.IsEmpty ? EndPending : SendWindow > 0 && connectionWindow > 0);

    public bool HasPending => HeadPending || EndPending || !DataPending.IsEmpty;

    // --- Request ---

    public Http2RequestHead Head { get; }

    /// <summary>An answer that was decided before any handler saw the request, or zero.</summary>
    public int RejectStatus { get; set; }

    public bool OwesContinue { get; set; }

    public long BodyStartedAt { get; set; }

    public bool Completed { get; set; }

    public bool IsEnded { get; private set; }

    /// <summary>Body bytes read by handlers.</summary>
    public long BodyRead { get; set; }

    public override ReadOnlySpan<byte> MethodName => Head.MethodName.In(Head.Bytes);

    public override ReadOnlySpan<byte> RawTarget => Method == HttpMethod.Connect ? Head.Host.In(Head.Bytes) : Head.Path.In(Head.Bytes);

    public override ReadOnlySpan<byte> Protocol => "HTTP/2.0"u8;

    /// <summary>Empty for "OPTIONS *" and CONNECT, as in HTTP/1.1.</summary>
    public override ReadOnlySpan<byte> PathAndQuery
    {
        get
        {
            ReadOnlySpan<byte> path = Head.Path.In(Head.Bytes);
            return path.StartsWith("/"u8) ? path : default;
        }
    }

    public override ReadOnlySpan<byte> Host
    {
        get
        {
            ReadOnlySpan<byte> host = Head.Host.In(Head.Bytes);
            int colon = host.LastIndexOf((byte)':');
            return colon < 0 || host[^1] == ']' ? host : host[..colon];
        }
    }

    public override long RequestContentLength => Head.ContentLength;

    public override bool HasRequestBody => _hasBody;

    public override long RequestLength => Head.Size + BodyReceived;

    public override int RequestHeaderCount => Head.Fields.Length;

    private bool _hasBody;

    public void Begin(Http2Session session, HttpServices services, Transport transport, long connectionId, int number, ProxyPreface? preface)
    {
        Begin(transport.Client);
        Preface = preface;
        _session = session;
        Services = services;
        Tls = transport as TlsTransport;
        Local = transport.Local;
        ConnectionId = connectionId;
        ConnectionRequests = number;

        ReceiveWindow = Http2Session.StreamWindow;
        Unacknowledged = 0;
        RemoteEnded = false;
        LocalEnded = false;
        IsGone = false;
        IsHandlerDone = false;
        HeadPending = false;
        DataPending = default;
        EndPending = false;
        InBatch = false;
        BatchHead = 0;
        BatchBody = 0;
        BatchFraming = 0;
        Urgency = 3;
        IsIncremental = false;
        HasPriority = false;
        LastServed = 0;
        WriteDeadline = long.MaxValue;
        WriteProgress = 0;
        ReadDeadline = long.MaxValue;
        ReadTimedOut = false;
        IsReadingStopped = false;
        BodyReceived = 0;
        RejectStatus = 0;
        OwesContinue = false;
        BodyStartedAt = 0;
        Completed = false;
        IsEnded = false;
        BodyRead = 0;
        _hasBody = false;
        BodyBytesQueued = 0;
    }

    /// <summary>Called once the headers are accepted.</summary>
    public void HeadDone()
    {
        Method = Head.Method;
        _hasBody = !RemoteEnded;
        OwesContinue = Head.ExpectsContinue && _hasBody;
    }

    /// <summary>Lets the handler start in a turn of its own.</summary>
    public void Start() => _turn.GetAwaiter().UnsafeOnCompleted(_run);

    /// <summary>Drops every reference, so that a pooled object keeps nothing alive.</summary>
    public void Release()
    {
        RunCleanups();
        Input.Clear();
        Head.Release();
        DataPending = default;
        _session = null;
        Location = null!;
        Server = null!;
        TrimBuffers();
    }

    public override bool TryGetHeader(KnownHeader name, out ReadOnlySpan<byte> value) => Head.TryGet(name, out value);

    public override bool TryGetHeader(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value) => Head.TryGet(name, out value);

    public override RequestHeader GetRequestHeader(int index)
    {
        HeaderField field = Head.Fields[index];
        return new RequestHeader(field.Name.In(Head.Bytes), field.Value.In(Head.Bytes), field.Known);
    }

    public override bool IsClientGone => Volatile.Read(ref IsGone);

    public override bool CanReadWhileWriting => true;

    public override bool CanSendTrailers => true;

    public override bool IsBodyReady => _session!.IsBodyReady(this);

    public override void StopReadingBody() => _session!.StopReading(this);

    protected override ValueTask<int> ReadBodyCoreAsync(Memory<byte> buffer) =>
        buffer.IsEmpty ? throw new ArgumentException("The buffer is empty.", nameof(buffer)) : _session!.ReadBodyAsync(this, buffer);

    // --- Response ---

    /// <summary>Body bytes passed on for sending.</summary>
    public long BodyBytesQueued { get; private set; }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    protected override async ValueTask SendAsync(ReadOnlyMemory<byte> data)
    {
        if (!await WriteAsync(data, end: false).ConfigureAwait(false))
        {
            throw Http2Session.ClientGone();
        }
    }

    public override async ValueTask EndAsync()
    {
        if (!await CompleteAsync().ConfigureAwait(false))
        {
            throw Http2Session.ClientGone();
        }

        IsEnded = true;
    }

    /// <summary>Sends what the handlers left to send. Returns false if the response could not be completed.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<bool> CompleteAsync()
    {
        ReadOnlyMemory<byte> body = default;
        if (!HasStarted)
        {
            PrepareHead();
            body = Body;
        }

        if (Encoder is not null && ResponseHasBody)
        {
            try
            {
                await FinishEncodingAsync(body).ConfigureAwait(false);
            }
            catch (HttpFailure)
            {
                return false;
            }

            Encoder!.Dispose();
            Encoder = null;
            return HasStarted && await WriteAsync(default, end: true).ConfigureAwait(false);
        }

        if (!HasStarted && !IsLengthUnknown)
        {
            ContentLength ??= body.Length;
        }

        if (ResponseHasBody && ContentLength is { } declared && BodyBytesQueued + body.Length != declared)
        {
            // A short body must not look complete.
            return false;
        }

        return await WriteAsync(body, end: true).ConfigureAwait(false);
    }

    private ValueTask<bool> WriteAsync(ReadOnlyMemory<byte> data, bool end)
    {
        bool head = !HasStarted;
        if (head)
        {
            Status = Status == 0 ? 200 : Status;
            HasStarted = true;
        }

        if (!ResponseHasBody)
        {
            // The head is all there is, whatever the handler still writes.
            data = default;
            end = true;
        }
        else if (ContentLength is { } declared)
        {
            if (BodyBytesQueued + data.Length > declared)
            {
                throw new InvalidOperationException("The response body is longer than its declared length.");
            }

            end |= !HasTrailers && BodyBytesQueued + data.Length == declared;
        }

        BodyBytesQueued += data.Length;
        return _session!.SendAsync(this, head, data, end);
    }

    /// <summary>Counts what was sent, once it is certain.</summary>
    public void BatchSent()
    {
        BytesSent += BatchHead + BatchBody + BatchFraming;
        BodyBytesSent += BatchBody;
        BatchDropped();
    }

    public void BatchDropped()
    {
        BatchHead = 0;
        BatchBody = 0;
        BatchFraming = 0;
        InBatch = false;
    }

    /// <summary>Makes the status say what really happened, as for HTTP/1.1.</summary>
    public void Settle()
    {
        IsComplete = Completed && LocalEnded && BodyBytesSent == BodyBytesQueued && BytesSent > 0;
        if (BytesSent == 0 && !DropConnection)
        {
            Status = IsGone ? 499 : 503;
        }
    }
}
