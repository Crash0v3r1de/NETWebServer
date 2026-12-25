using NETWebServer.Net;
using NETWebServer.Net.Tls;
using NETWebServer.Platform;
using NETWebServer.Protocols.Http2;

namespace NETWebServer.Http.Server;

/// <summary>
/// A request and response on one stream. The handler's flow uses it like any other exchange. The
/// fields in the first group belong to the session and are used only inside its lock.
/// </summary>
internal sealed class Http2Exchange : StreamExchange
{
    private readonly Action _run;
    private readonly PromptWork _turn = new();
    private Http2Session? _session;

    public Http2Exchange(int maxHeaders)
        : base(maxHeaders)
    {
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

    public readonly ReceivedData Input = new();
    public readonly Signal Written = new();
    public readonly Signal Readable = new();

    /// <summary>Whether something can be put into the output buffer now.</summary>
    public bool IsSendable(long connectionWindow) =>
        HeadPending || (DataPending.IsEmpty ? EndPending : SendWindow > 0 && connectionWindow > 0);

    public bool HasPending => HeadPending || EndPending || !DataPending.IsEmpty;

    public override ReadOnlySpan<byte> Protocol => "HTTP/2.0"u8;

    public void Begin(Http2Session session, HttpServices services, Transport transport, long connectionId, int number, ProxyPreface? preface)
    {
        Begin(services, transport.Client, transport.Local, transport as TlsTransport, connectionId, number, preface);
        _session = session;
        ReceiveWindow = Http2Session.StreamWindow;
        Unacknowledged = 0;
        RemoteEnded = false;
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
    }

    /// <summary>Lets the handler start in a turn of its own.</summary>
    public void Start() => _turn.GetAwaiter().UnsafeOnCompleted(_run);

    public override void Release()
    {
        base.Release();
        Input.Clear();
        DataPending = default;
        _session = null;
    }

    public override bool IsClientGone => Volatile.Read(ref IsGone);

    public override bool IsBodyReady => _session!.IsBodyReady(this);

    public override void StopReadingBody() => _session!.StopReading(this);

    protected override ValueTask<int> ReadBodyCoreAsync(Memory<byte> buffer) =>
        buffer.IsEmpty ? throw new ArgumentException("The buffer is empty.", nameof(buffer)) : _session!.ReadBodyAsync(this, buffer);

    protected override ValueTask<bool> TransmitAsync(bool head, ReadOnlyMemory<byte> data, bool end) => _session!.SendAsync(this, head, data, end);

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
}
