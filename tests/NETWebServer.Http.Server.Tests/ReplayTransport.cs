using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks.Sources;
using NETWebServer.Net;

namespace NETWebServer.Http.Server.Tests;

/// <summary>Gives the same request again and again, and measures allocation between two of them.</summary>
internal sealed class ReplayTransport : Transport, IValueTaskSource<IoResult>, IThreadPoolWorkItem
{
    private readonly byte[] _request;
    private readonly int _from;
    private readonly int _to;
    private readonly bool _asynchronous;
    private ManualResetValueTaskSourceCore<IoResult> _source = new() { RunContinuationsAsynchronously = false };
    private IoResult _result;
    private int _requests;
    private long _before;

    public ReplayTransport(byte[] request, int from, int to, bool asynchronous)
    {
        _request = request;
        _from = from;
        _to = to;
        _asynchronous = asynchronous;
        Client = ClientAddress.From(new IPEndPoint(IPAddress.Loopback, 1));
        Local = Client;
    }

    public TaskCompletionSource<long> Allocated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override ValueTask<IoResult> WaitForDataAsync()
    {
        _requests++;
        if (_requests == _from)
        {
            _before = GC.GetTotalAllocatedBytes(precise: true);
        }
        else if (_requests == _to)
        {
            Allocated.TrySetResult(GC.GetTotalAllocatedBytes(precise: true) - _before);
            return Complete(new IoResult(0, SocketError.ConnectionReset));
        }

        return Complete(new IoResult(0, SocketError.Success));
    }

    public override ValueTask<IoResult> ReceiveAsync(Memory<byte> buffer)
    {
        _request.CopyTo(buffer);
        return Complete(new IoResult(_request.Length, SocketError.Success));
    }

    public override ValueTask<IoResult> SendAsync(ReadOnlyMemory<byte> data) => Complete(new IoResult(data.Length, SocketError.Success));

    public override ValueTask ShutdownSendAsync() => default;

    public override void AllowBothDirections()
    {
    }

    public override bool IsReadable(out bool ended) => ended = false;

    public override void Close()
    {
    }

    public override void Abort()
    {
    }

    public void Execute() => _source.SetResult(_result);

    public IoResult GetResult(short token) => _source.GetResult(token);

    public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);

    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _source.OnCompleted(continuation, state, token, flags);

    protected override void Dispose(bool disposing)
    {
    }

    private ValueTask<IoResult> Complete(IoResult result)
    {
        if (!_asynchronous)
        {
            return new ValueTask<IoResult>(result);
        }

        _result = result;
        _source.Reset();
        ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        return new ValueTask<IoResult>(this, _source.Version);
    }
}
