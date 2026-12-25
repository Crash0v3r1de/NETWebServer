using System.Runtime.CompilerServices;
using NETWebServer.Net;
using NETWebServer.Net.Tls;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Http.Server;

/// <summary>What requests have in common when each one has a stream of its own, in HTTP/2 and HTTP/3.</summary>
internal abstract class StreamExchange(int maxHeaders) : HttpExchange
{
    private bool _hasBody;

    // --- Request ---

    public StreamRequestHead Head { get; } = new(maxHeaders);

    /// <summary>An answer that was decided before any handler saw the request, or zero.</summary>
    public int RejectStatus { get; set; }

    public bool OwesContinue { get; set; }

    public long BodyStartedAt { get; set; }

    public bool Completed { get; set; }

    public bool IsEnded { get; private set; }

    /// <summary>Body bytes that have arrived.</summary>
    public long BodyReceived { get; set; }

    /// <summary>Body bytes read by handlers.</summary>
    public long BodyRead { get; set; }

    /// <summary>The end of the response is on its way or was sent.</summary>
    public bool LocalEnded { get; set; }

    public override ReadOnlySpan<byte> MethodName => Head.MethodName.In(Head.Bytes);

    public override ReadOnlySpan<byte> RawTarget => Method == HttpMethod.Connect ? Head.Host.In(Head.Bytes) : Head.Path.In(Head.Bytes);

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

    public override bool CanReadWhileWriting => true;

    public override bool CanSendTrailers => true;

    protected void Begin(HttpServices services, ClientAddress client, ClientAddress local, ITlsConnection? tls, long connectionId, int number, ProxyPreface? preface)
    {
        Begin(client);
        Preface = preface;
        Services = services;
        Tls = tls;
        Local = local;
        ConnectionId = connectionId;
        ConnectionRequests = number;
        LocalEnded = false;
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
    public void HeadDone(bool hasBody)
    {
        Method = Head.Method;
        _hasBody = hasBody;
        OwesContinue = Head.ExpectsContinue && hasBody;
    }

    /// <summary>Drops every reference, so that a pooled object keeps nothing alive.</summary>
    public virtual void Release()
    {
        RunCleanups();
        Head.Release();
        Tls = null;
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

    // --- Response ---

    /// <summary>Body bytes passed on for sending.</summary>
    public long BodyBytesQueued { get; private set; }

    /// <summary>Sends parts of the response. Returns false if the client is gone.</summary>
    /// <param name="head">Whether the head comes first.</param>
    /// <param name="data">The next bytes of the body.</param>
    /// <param name="end">Whether the response ends here, after its trailers.</param>
    protected abstract ValueTask<bool> TransmitAsync(bool head, ReadOnlyMemory<byte> data, bool end);

    public static HttpFailure ClientGone() => new(400, "the client closed the connection or the stream");

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    protected override async ValueTask SendAsync(ReadOnlyMemory<byte> data)
    {
        if (!await WriteAsync(data, end: false).ConfigureAwait(false))
        {
            throw ClientGone();
        }
    }

    public override async ValueTask EndAsync()
    {
        if (!await CompleteAsync().ConfigureAwait(false))
        {
            throw ClientGone();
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
        return TransmitAsync(head, data, end);
    }

    /// <summary>Makes the status say what really happened, as for HTTP/1.1.</summary>
    public void Settle(bool isGone)
    {
        IsComplete = Completed && LocalEnded && BodyBytesSent == BodyBytesQueued && BytesSent > 0;
        if (BytesSent == 0 && !DropConnection)
        {
            Status = isGone ? 499 : 503;
        }
    }
}
