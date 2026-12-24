using System.Buffers.Text;
using System.Net;
using System.Net.Sockets;

namespace NETWebServer.Bench.Runner.Load;

/// <summary>
/// One client connection that sends prepared bytes and reads answers. It understands only what the
/// test servers send: a status line, headers and Content-Length.
/// </summary>
internal sealed class RawConnection(IPEndPoint server, int bufferSize = 64 * 1024) : IDisposable
{
    private readonly byte[] _buffer = new byte[bufferSize];
    private Socket? _socket;
    private int _start;
    private int _end;
    private long _bodyLeft;
    private int _status;

    public bool IsOpen => _socket is not null;

    /// <summary>Whether the server has not closed the connection. For connections that expect no data.</summary>
    public bool IsAlive => _socket is { } socket && !socket.Poll(0, SelectMode.SelectRead);

    public async ValueTask ConnectAsync(IPEndPoint? from = null, CancellationToken stop = default)
    {
        var socket = new Socket(server.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            if (from is not null)
            {
                socket.Bind(from);
            }

            await socket.ConnectAsync(server, stop);
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        _socket = socket;
        _start = _end = 0;
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken stop = default)
    {
        Socket socket = _socket ?? throw new IOException("not connected");
        while (bytes.Length > 0)
        {
            bytes = bytes[await socket.SendAsync(bytes, SocketFlags.None, stop)..];
        }
    }

    /// <summary>Reads one answer and returns its status code. The body is counted and dropped.</summary>
    /// <exception cref="IOException">The connection ended or the answer was not understood.</exception>
    public async ValueTask<int> ReadResponseAsync(CancellationToken stop = default)
    {
        int headEnd;
        while ((headEnd = _buffer.AsSpan(_start, _end - _start).IndexOf("\r\n\r\n"u8)) < 0)
        {
            if (_start > 0)
            {
                _buffer.AsSpan(_start, _end - _start).CopyTo(_buffer);
                _end -= _start;
                _start = 0;
            }

            if (_end == _buffer.Length)
            {
                throw new IOException("the response head is too large");
            }

            _end += await ReceiveAsync(_buffer.AsMemory(_end), stop);
        }

        (int status, long length) = ParseHead(_buffer.AsSpan(_start, headEnd + 2));
        _start += headEnd + 4;
        while (length > _end - _start)
        {
            length -= _end - _start;
            _start = 0;
            _end = 0;
            _end = await ReceiveAsync(_buffer, stop);
        }

        _start += (int)length;
        return status;
    }

    /// <summary>
    /// Connects without .NET's socket events, for use with the Try methods. A socket that was never used
    /// asynchronously costs no thread wake-ups when data arrives.
    /// </summary>
    public void Connect()
    {
        var socket = new Socket(server.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            socket.Connect(server);
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        _socket = socket;
        StopWaiting();
    }

    /// <summary>Prepares a connected connection for the Try methods.</summary>
    public void StopWaiting()
    {
        Socket socket = _socket ?? throw new IOException("not connected");
        socket.Blocking = false;
        _start = _end = 0;
        _bodyLeft = 0;
        _status = 0;
    }

    /// <summary>Sends what the system accepts now and returns how much that was.</summary>
    public int TrySend(ReadOnlySpan<byte> bytes)
    {
        Socket socket = _socket ?? throw new IOException("not connected");
        int sent = socket.Send(bytes, SocketFlags.None, out SocketError error);
        return error switch
        {
            SocketError.Success => sent,
            SocketError.WouldBlock => 0,
            _ => throw new SocketException((int)error),
        };
    }

    /// <summary>Returns the status code if the whole answer is here, or 0 if more must arrive.</summary>
    /// <exception cref="IOException">The connection ended or the answer was not understood.</exception>
    public int TryReadResponse()
    {
        while (true)
        {
            if (_status == 0 && _buffer.AsSpan(_start, _end - _start).IndexOf("\r\n\r\n"u8) is >= 0 and int headEnd)
            {
                (_status, _bodyLeft) = ParseHead(_buffer.AsSpan(_start, headEnd + 2));
                _start += headEnd + 4;
            }

            if (_status != 0)
            {
                int part = (int)Math.Min(_bodyLeft, _end - _start);
                _start += part;
                _bodyLeft -= part;
                if (_bodyLeft == 0)
                {
                    int status = _status;
                    _status = 0;
                    return status;
                }
            }

            if (_start > 0)
            {
                _buffer.AsSpan(_start, _end - _start).CopyTo(_buffer);
                _end -= _start;
                _start = 0;
            }

            if (_end == _buffer.Length)
            {
                throw new IOException("the response head is too large");
            }

            Socket socket = _socket ?? throw new IOException("not connected");
            int read = socket.Receive(_buffer.AsSpan(_end), SocketFlags.None, out SocketError error);
            if (error == SocketError.WouldBlock)
            {
                return 0;
            }

            if (error != SocketError.Success)
            {
                throw new SocketException((int)error);
            }

            _end += read > 0 ? read : throw new IOException("the server closed the connection");
        }
    }

    /// <summary>Reads a few bytes slowly, for a client on a bad connection.</summary>
    public ValueTask<int> ReceiveSomeAsync(int count, CancellationToken stop) => ReceiveAsync(_buffer.AsMemory(0, count), stop);

    /// <summary>
    /// Ends the connection at once with a reset, so that thousands of closed connections do not
    /// keep their port numbers in use for minutes.
    /// </summary>
    public void Close()
    {
        if (Interlocked.Exchange(ref _socket, null) is { } socket)
        {
            socket.LingerState = new LingerOption(true, 0);
            socket.Dispose();
        }
    }

    public void Dispose() => Close();

    private async ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken stop)
    {
        Socket socket = _socket ?? throw new IOException("not connected");
        int read = await socket.ReceiveAsync(buffer, SocketFlags.None, stop);
        return read > 0 ? read : throw new IOException("the server closed the connection");
    }

    internal static (int Status, long Length) ParseHead(ReadOnlySpan<byte> head)
    {
        if (!head.StartsWith("HTTP/1.1 "u8) || !Utf8Parser.TryParse(head[9..], out int status, out int digits) || digits != 3)
        {
            throw new IOException("the response has no valid status line");
        }

        ReadOnlySpan<byte> name = "content-length:"u8;
        while (head.IndexOf("\r\n"u8) is >= 0 and int end)
        {
            ReadOnlySpan<byte> line = head[..end];
            if (line.Length > name.Length && System.Text.Ascii.EqualsIgnoreCase(line[..name.Length], name)
                && Utf8Parser.TryParse(line[name.Length..].TrimStart((byte)' '), out long length, out _))
            {
                return (status, length);
            }

            head = head[(end + 2)..];
        }

        throw new IOException("the response has no Content-Length");
    }
}
