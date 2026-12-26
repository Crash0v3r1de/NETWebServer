using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Tasks.Sources;
using Microsoft.Win32.SafeHandles;
using NETWebServer.Platform;

namespace NETWebServer.Net;

/// <summary>A plain TCP connection.</summary>
public sealed class SocketTransport : Transport
{
    private readonly Socket _socket;

    // HTTP/1.1 sends and receives in turns, so one operation object is enough and saves memory.
    private readonly Operation _operation = new();
    private Operation? _sending;

    public SocketTransport(Socket socket)
    {
        _socket = socket;
        if (socket.AddressFamily == AddressFamily.Unix)
        {
            return;
        }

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

    public override ValueTask<IoResult> WaitForDataAsync() => _operation.WaitAsync(_socket);

    public override ValueTask<IoResult> ReceiveAsync(Memory<byte> buffer) => _operation.ReceiveAsync(_socket, buffer);

    public override ValueTask<IoResult> SendAsync(ReadOnlyMemory<byte> data) => (_sending ?? _operation).SendAsync(_socket, data);

    public override bool SendsFiles => OperatingSystem.IsLinux();

    public override IoResult SendFile(ReadOnlySpan<byte> before, SafeFileHandle file, long position, int count)
    {
        try
        {
            int sent = FileSender.Send(_socket.SafeHandle, before, file, position, count);
            return new IoResult(Math.Max(sent, 0), sent < 0 ? SocketError.ConnectionReset : SocketError.Success);
        }
        catch (ObjectDisposedException)
        {
            return new IoResult(0, SocketError.OperationAborted);
        }
    }

    public override void AllowBothDirections() => _sending ??= new Operation();

    public override bool IsReadable(out bool ended)
    {
        ended = false;
        try
        {
            bool readable = _socket.Poll(0, SelectMode.SelectRead);
            ended = readable && _socket.Available == 0;
            return readable;
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            ended = true;
            return true;
        }
    }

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
            _sending?.Dispose();
        }
    }

    // The argument stops each operation from capturing the execution context, which nothing here uses.
    private sealed class Operation() : SocketAsyncEventArgs(true), IValueTaskSource<IoResult>
    {
        private ManualResetValueTaskSourceCore<IoResult> _source;

        // Set while waiting for data, on systems where a wait can end too early.
        private Socket? _waiting;

        /// <summary>
        /// Waits with an empty receive. On Linux and macOS such a receive can end because of data
        /// that was read long ago, so it starts again until there is something to read. Otherwise
        /// the caller would take a buffer and stop its idle timeout for nothing.
        /// </summary>
        public ValueTask<IoResult> WaitAsync(Socket socket)
        {
            _source.Reset();
            SetBuffer(Memory<byte>.Empty);
            _waiting = OperatingSystem.IsWindows() ? null : socket;
            try
            {
                while (!socket.ReceiveAsync(this))
                {
                    if (!EndedTooEarly())
                    {
                        return new ValueTask<IoResult>(Finish());
                    }
                }

                return new ValueTask<IoResult>(this, _source.Version);
            }
            catch (ObjectDisposedException)
            {
                _waiting = null;
                return new ValueTask<IoResult>(new IoResult(0, SocketError.OperationAborted));
            }
        }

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

        protected override void OnCompleted(SocketAsyncEventArgs e)
        {
            try
            {
                while (EndedTooEarly())
                {
                    if (_waiting!.ReceiveAsync(this))
                    {
                        return;
                    }
                }
            }
            catch (ObjectDisposedException)
            {
                _waiting = null;
                _source.SetResult(new IoResult(0, SocketError.OperationAborted));
                return;
            }

            _source.SetResult(Finish());
        }

        private bool EndedTooEarly()
        {
            try
            {
                return _waiting is not null && SocketError == SocketError.Success && !_waiting.Poll(0, SelectMode.SelectRead);
            }
            catch (SocketException)
            {
                // The next receive reports it.
                return false;
            }
        }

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
            _waiting = null;

            // Do not keep a pooled buffer reachable from an idle connection.
            SetBuffer(Memory<byte>.Empty);
            return result;
        }
    }
}
