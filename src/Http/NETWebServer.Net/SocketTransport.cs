using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Tasks.Sources;

namespace NETWebServer.Net;

/// <summary>A plain TCP connection.</summary>
public sealed class SocketTransport : Transport
{
    private readonly Socket _socket;

    // HTTP/1.1 sends and receives in turns, so one operation object is enough and saves memory.
    private readonly Operation _operation = new();

    public SocketTransport(Socket socket)
    {
        _socket = socket;
        try
        {
            socket.NoDelay = true;
            Client = ClientAddress.From(socket.RemoteEndPoint);
            Local = ClientAddress.From(socket.LocalEndPoint);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            // The client is already gone. The first read reports it.
        }
    }

    public override ValueTask<IoResult> WaitForDataAsync() => _operation.ReceiveAsync(_socket, Memory<byte>.Empty);

    public override ValueTask<IoResult> ReceiveAsync(Memory<byte> buffer) => _operation.ReceiveAsync(_socket, buffer);

    public override ValueTask<IoResult> SendAsync(ReadOnlyMemory<byte> data) => _operation.SendAsync(_socket, data);

    public override ValueTask ShutdownSendAsync()
    {
        ShutdownSend();
        return default;
    }

    private void ShutdownSend()
    {
        try
        {
            _socket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            // Already closed by the client.
        }
    }

    public override void Close()
    {
        // Windows resets a connection that is closed while a receive is waiting, unless the end of
        // the stream was sent first.
        ShutdownSend();
        _socket.Dispose();
    }

    public override void Abort()
    {
        // Closing with a zero timeout resets the connection, so the system frees unsent data now
        // instead of holding it for a client that does not read.
        _socket.Close(0);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _socket.Dispose();
            _operation.Dispose();
        }
    }

    // The argument stops each operation from capturing the execution context, which nothing here uses.
    private sealed class Operation() : SocketAsyncEventArgs(true), IValueTaskSource<IoResult>
    {
        private ManualResetValueTaskSourceCore<IoResult> _source;

        public ValueTask<IoResult> ReceiveAsync(Socket socket, Memory<byte> buffer)
        {
            SetBuffer(buffer);
            return Start(socket, receive: true);
        }

        public ValueTask<IoResult> SendAsync(Socket socket, ReadOnlyMemory<byte> data)
        {
            // The socket only reads from the buffer when sending.
            SetBuffer(MemoryMarshal.AsMemory(data));
            return Start(socket, receive: false);
        }

        public IoResult GetResult(short token) => _source.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _source.OnCompleted(continuation, state, token, flags);

        protected override void OnCompleted(SocketAsyncEventArgs e) => _source.SetResult(Finish());

        private ValueTask<IoResult> Start(Socket socket, bool receive)
        {
            _source.Reset();
            try
            {
                return (receive ? socket.ReceiveAsync(this) : socket.SendAsync(this))
                    ? new ValueTask<IoResult>(this, _source.Version)
                    : new ValueTask<IoResult>(Finish());
            }
            catch (ObjectDisposedException)
            {
                return new ValueTask<IoResult>(new IoResult(0, SocketError.OperationAborted));
            }
        }

        private IoResult Finish()
        {
            var result = new IoResult(BytesTransferred, SocketError);

            // Do not keep a pooled buffer reachable from an idle connection.
            SetBuffer(Memory<byte>.Empty);
            return result;
        }
    }
}
