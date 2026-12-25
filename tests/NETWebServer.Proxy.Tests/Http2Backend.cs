using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;
using NETWebServer.Core;
using NETWebServer.Protocols.Http2;

namespace NETWebServer.Proxy.Tests;

/// <summary>One request on a stream, with what is needed to answer it in any way.</summary>
internal sealed class Http2Call(Http2Backend.Connection connection, int stream, string[] headers)
{
    public Channel<byte[]> Input { get; } = Channel.CreateUnbounded<byte[]>();

    public int Stream => stream;

    /// <summary>Lines such as <c>:path: /</c>.</summary>
    public string[] Headers => headers;

    public Http2Backend.Connection Connection => connection;

    public string? Header(string name) => headers.FirstOrDefault(h => h.StartsWith(name + ": ", StringComparison.Ordinal))?[(name.Length + 2)..];

    public async Task<string> ReadBodyAsync()
    {
        var body = new MemoryStream();
        await foreach (byte[] part in Input.Reader.ReadAllAsync())
        {
            body.Write(part);
        }

        return Encoding.Latin1.GetString(body.ToArray());
    }

    public Task Head(string[] lines, bool end = false) => connection.SendAsync(
        Http2FrameType.Headers, Http2Flags.EndHeaders | (end ? Http2Flags.EndStream : 0), stream, Http2Backend.Block(lines));

    /// <summary>Sends data in frames of the allowed size, as far as the windows allow.</summary>
    public async Task Data(string data, bool end = false)
    {
        byte[] bytes = Encoding.Latin1.GetBytes(data);
        int start = 0;
        do
        {
            int count = Math.Min(bytes.Length - start, Http2Defaults.MaxFrameSize);
            await connection.ReserveAsync(stream, count);
            await connection.SendAsync(Http2FrameType.Data, end && start + count == bytes.Length ? Http2Flags.EndStream : 0, stream, bytes[start..(start + count)]);
            start += count;
        }
        while (start < bytes.Length);
    }

    public Task Reset(Http2Error error) => connection.SendAsync(Http2FrameType.ResetStream, 0, stream, [0, 0, 0, (byte)error]);

    public async Task Reply(string body, params string[] more)
    {
        await Head([":status: 200", .. more]);
        await Data(body, end: true);
    }
}

/// <summary>A server that speaks HTTP/2, on raw frames, so that it can also misbehave.</summary>
internal sealed class Http2Backend : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Func<Http2Call, Task> _handler;
    private readonly X509Certificate2? _certificate;
    private readonly ConcurrentBag<Task> _tasks = [];
    private readonly ConcurrentDictionary<Connection, bool> _open = [];
    private int _connections;

    public Http2Backend(Func<Http2Call, Task> handler, X509Certificate2? certificate = null)
    {
        _handler = handler;
        _certificate = certificate;
        _listener.Start();
        _tasks.Add(AcceptAsync());
    }

    public string Address => $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    public int Connections => Volatile.Read(ref _connections);

    public int Open => _open.Count;

    public ConcurrentQueue<Http2Call> Calls { get; } = [];

    /// <summary>The payload of the first SETTINGS frame.</summary>
    public byte[] Settings { get; init; } = [];

    /// <summary>Whether data is acknowledged with window updates.</summary>
    public bool OpensWindow { get; init; } = true;

    public static byte[] Block(params string[] lines)
    {
        var writer = new ByteWriter(new byte[100_000]);
        foreach (string line in lines)
        {
            int colon = line.IndexOf(": ", 1, StringComparison.Ordinal);
            HpackEncoder.Write(ref writer, Encoding.Latin1.GetBytes(line[..colon]), Encoding.Latin1.GetBytes(line[(colon + 2)..]));
        }

        return writer.Written.ToArray();
    }

    /// <summary>Tells every client that the connection will end.</summary>
    public async Task GoAwayAsync(int lastStream)
    {
        foreach (Connection connection in _open.Keys)
        {
            await connection.SendAsync(Http2FrameType.GoAway, 0, 0, [0, 0, 0, (byte)lastStream, 0, 0, 0, 0]);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Dispose();
        foreach (Connection connection in _open.Keys)
        {
            connection.Dispose();
        }

        await Task.WhenAll(_tasks).WaitAsync(TimeSpan.FromSeconds(20));
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            Socket socket;
            try
            {
                socket = await _listener.AcceptSocketAsync();
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                // It was stopped, perhaps between two calls.
                return;
            }

            Interlocked.Increment(ref _connections);
            _tasks.Add(ServeAsync(socket));
        }
    }

    private async Task ServeAsync(Socket socket)
    {
        Stream stream = new NetworkStream(socket, ownsSocket: true);
        var connection = new Connection(stream);
        try
        {
            if (_certificate is not null)
            {
                var tls = new SslStream(stream);
                connection = new Connection(tls);
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate, ApplicationProtocols = [SslApplicationProtocol.Http2] });
            }

            _open[connection] = true;
            await connection.SendAsync(Http2FrameType.Settings, 0, 0, Settings);
            byte[] preface = new byte[Http2Defaults.Preface.Length];
            await connection.Stream.ReadExactlyAsync(preface);
            Assert.True(preface.AsSpan().SequenceEqual(Http2Defaults.Preface));
            await ReadAsync(connection);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or System.Security.Authentication.AuthenticationException)
        {
            // The other side has ended the connection, or the test has.
        }
        finally
        {
            _open.TryRemove(connection, out _);
            connection.Dispose();
        }
    }

    private async Task ReadAsync(Connection connection)
    {
        var decoder = new HpackDecoder();
        var calls = new Dictionary<int, Http2Call>();
        byte[] head = new byte[Http2FrameHeader.Size];
        try
        {
            while (true)
            {
                await connection.Stream.ReadExactlyAsync(head);
                Http2FrameHeader frame = Http2FrameHeader.Read(head);
                byte[] payload = new byte[frame.Length];
                await connection.Stream.ReadExactlyAsync(payload);
                connection.Frames.Enqueue((frame.Type, frame.StreamId, payload));
                switch (frame.Type)
                {
                    case Http2FrameType.Headers:
                        var list = new List<string>();
                        while (!frame.Has(Http2Flags.EndHeaders))
                        {
                            await connection.Stream.ReadExactlyAsync(head);
                            Http2FrameHeader next = Http2FrameHeader.Read(head);
                            Assert.Equal((Http2FrameType.Continuation, frame.StreamId), (next.Type, next.StreamId));
                            byte[] more = new byte[next.Length];
                            await connection.Stream.ReadExactlyAsync(more);
                            payload = [.. payload, .. more];
                            frame = new Http2FrameHeader(0, frame.Type, frame.Flags | next.Flags, frame.StreamId);
                        }

                        var sink = new Lines(list);
                        Assert.True(decoder.TryDecode(payload, ref sink));
                        var call = new Http2Call(connection, frame.StreamId, [.. list]);
                        calls.Add(frame.StreamId, call);
                        Calls.Enqueue(call);
                        End(frame, call);
                        _tasks.Add(HandleAsync(call));
                        break;

                    case Http2FrameType.Data:
                        call = calls[frame.StreamId];
                        await call.Input.Writer.WriteAsync(payload);
                        End(frame, call);
                        if (OpensWindow && payload.Length > 0)
                        {
                            byte[] size = [0, (byte)(payload.Length >> 16), (byte)(payload.Length >> 8), (byte)payload.Length];
                            await connection.SendAsync(Http2FrameType.WindowUpdate, 0, 0, size);
                            await connection.SendAsync(Http2FrameType.WindowUpdate, 0, frame.StreamId, size);
                        }

                        break;

                    case Http2FrameType.ResetStream:
                        calls[frame.StreamId].Input.Writer.TryComplete();
                        break;

                    case Http2FrameType.WindowUpdate:
                        connection.Open(frame.StreamId, BinaryPrimitives.ReadInt32BigEndian(payload));
                        break;

                    case Http2FrameType.Settings when !frame.Has(Http2Flags.Ack):
                        await connection.SendAsync(Http2FrameType.Settings, Http2Flags.Ack, 0, []);
                        break;
                }
            }
        }
        finally
        {
            foreach (Http2Call call in calls.Values)
            {
                call.Input.Writer.TryComplete();
            }
        }
    }

    private static void End(Http2FrameHeader frame, Http2Call call)
    {
        if (frame.Has(Http2Flags.EndStream))
        {
            call.Input.Writer.TryComplete();
        }
    }

    private async Task HandleAsync(Http2Call call)
    {
        try
        {
            await _handler(call);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // The proxy has gone away.
        }
    }

    private readonly struct Lines(List<string> list) : IHeaderSink
    {
        public void OnHeader(scoped ReadOnlySpan<byte> name, scoped ReadOnlySpan<byte> value) => list.Add($"{Encoding.Latin1.GetString(name)}: {Encoding.Latin1.GetString(value)}");
    }

    internal sealed class Connection(Stream stream) : IDisposable
    {
        private readonly SemaphoreSlim _turn = new(1);

        public Stream Stream => stream;

        public ConcurrentQueue<(Http2FrameType Type, int Stream, byte[] Payload)> Frames { get; } = [];

        // The proxy announces the usual window for streams, so both start with the same size.
        private readonly Dictionary<int, long> _windows = [];

        public void Open(int id, int bytes)
        {
            lock (_windows)
            {
                _windows[id] = _windows.GetValueOrDefault(id, id == 0 ? Http2Defaults.WindowSize : 64 * 1024) + bytes;
            }
        }

        public async Task ReserveAsync(int id, int bytes)
        {
            for (int i = 0; i < 1000; i++)
            {
                lock (_windows)
                {
                    long all = _windows.GetValueOrDefault(0, Http2Defaults.WindowSize);
                    long own = _windows.GetValueOrDefault(id, 64 * 1024);
                    if (Math.Min(all, own) >= bytes)
                    {
                        _windows[0] = all - bytes;
                        _windows[id] = own - bytes;
                        return;
                    }
                }

                await Task.Delay(5);
            }

            throw new IOException("the window did not open");
        }

        public async Task SendAsync(Http2FrameType type, Http2Flags flags, int id, byte[] payload)
        {
            byte[] frame = new byte[Http2FrameHeader.Size + payload.Length];
            new Http2FrameHeader(payload.Length, type, flags, id).Write(frame);
            payload.CopyTo(frame, Http2FrameHeader.Size);
            await _turn.WaitAsync();
            try
            {
                await stream.WriteAsync(frame);
                await stream.FlushAsync();
            }
            finally
            {
                _turn.Release();
            }
        }

        public void Dispose() => stream.Dispose();
    }
}
