using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks.Sources;
using NETWebServer.Net;

namespace NETWebServer.Http.Server.Tests;

/// <summary>The resource target of zero bytes for each keep-alive request.</summary>
public class AllocationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Keep_alive_requests_allocate_nothing(bool asynchronous)
    {
#if DEBUG
        Assert.Skip("Debug builds allocate for every async method. Run with -c Release.");
#endif
        await using var server = new TestServer("keepalive_requests 1000000;", listen: false, keepAccessLog: false);
        const int WarmUp = 5_000;
        const int Measured = 100_000;
        var transport = new ReplayTransport(
            "GET /hello HTTP/1.1\r\nHost: example.com\r\nUser-Agent: test\r\nAccept: */*\r\n\r\n"u8.ToArray(), WarmUp, WarmUp + Measured, asynchronous);
        server.Connections.TryReserve(transport.Client);
        server.Connections.Start(server.Endpoint.Create(transport), transport.Client);
        long bytes = await transport.Allocated.Task.WaitAsync(TimeSpan.FromSeconds(60));

        // The smallest object is 24 bytes, so this proves that requests do not allocate. The rest is
        // the pools growing when the request moves to a thread that has not served one before.
        Assert.True(bytes / (double)Measured < 8, $"{bytes} bytes for {Measured} requests");
    }

    /// <summary>Gives the same request again and again, and measures allocation between two of them.</summary>
    private sealed class ReplayTransport : Transport, IValueTaskSource<IoResult>, IThreadPoolWorkItem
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

        public override void ShutdownSend()
        {
        }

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
}
