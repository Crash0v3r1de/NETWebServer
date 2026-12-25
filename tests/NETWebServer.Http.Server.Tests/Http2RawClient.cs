using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using NETWebServer.Core;
using NETWebServer.Protocols.Http2;

namespace NETWebServer.Http.Server.Tests;

internal sealed record Frame(Http2FrameHeader Header, byte[] Payload)
{
    public Http2FrameType Type => Header.Type;

    /// <summary>For RST_STREAM the error, for GOAWAY its error.</summary>
    public Http2Error Error => (Http2Error)BinaryPrimitives.ReadInt32BigEndian(Payload.AsSpan(Type == Http2FrameType.GoAway ? 4 : 0));
}

/// <summary>Sends any frames, also those that no real client would send.</summary>
internal sealed class Http2RawClient : IDisposable
{
    private readonly NetworkStream _stream;
    private readonly HpackDecoder _decoder = new();

    private Http2RawClient(Socket socket) => _stream = new NetworkStream(socket, ownsSocket: true);

    /// <param name="server">The server.</param>
    /// <param name="settings">The payload of the first SETTINGS frame, or null to send nothing at all.</param>
    public static async Task<Http2RawClient> ConnectAsync(TestServer server, string? settings = "")
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await socket.ConnectAsync(server.Listener!.Address);
        var client = new Http2RawClient(socket);
        if (settings is not null)
        {
            await client.SendAsync(Http2Defaults.Preface.ToArray());
            await client.SendAsync(Http2FrameType.Settings, 0, 0, settings);
        }

        return client;
    }

    public void Dispose() => _stream.Dispose();

    public Task SendAsync(byte[] bytes) => _stream.WriteAsync(bytes).AsTask();

    public Task SendAsync(Http2FrameType type, Http2Flags flags, int stream, string hex) => SendAsync(Frame(type, flags, stream, Convert.FromHexString(hex.Replace(" ", "", StringComparison.Ordinal))));

    public Task SendAsync(Http2FrameType type, Http2Flags flags, int stream, byte[] payload) => SendAsync(Frame(type, flags, stream, payload));

    public static byte[] Frame(Http2FrameType type, Http2Flags flags, int stream, byte[] payload)
    {
        byte[] frame = new byte[Http2FrameHeader.Size + payload.Length];
        new Http2FrameHeader(payload.Length, type, flags, stream).Write(frame);
        payload.CopyTo(frame, Http2FrameHeader.Size);
        return frame;
    }

    /// <summary>Encodes lines such as <c>:path: /</c>.</summary>
    public static byte[] Block(params string[] lines)
    {
        var writer = new ByteWriter(new byte[100_000]);
        foreach (string line in lines)
        {
            int colon = line.IndexOf(": ", 1, StringComparison.Ordinal);

            // Literal names, because the encoder would change them to lower case.
            byte[] name = Encoding.Latin1.GetBytes(line[..colon]);
            writer.Append([0, (byte)name.Length]);
            writer.Append(name);
            byte[] value = Encoding.Latin1.GetBytes(line[(colon + 2)..]);
            int length = value.Length;
            writer.Append((byte)Math.Min(length, 127));
            for (length -= 127; length >= 0; length = length < 128 ? -1 : length >> 7)
            {
                writer.Append((byte)(length < 128 ? length : length & 127 | 128));
            }

            writer.Append(value);
        }

        return writer.Written.ToArray();
    }

    public static byte[] Request(int stream, string path, string method = "GET", bool end = true, params string[] more) => Frame(
        Http2FrameType.Headers, Http2Flags.EndHeaders | (end ? Http2Flags.EndStream : 0), stream,
        Block([$":method: {method}", ":scheme: http", $":path: {path}", ":authority: a", .. more]));

    /// <summary>The next frame, or null at the end of the connection.</summary>
    public async Task<Frame?> ReadAsync()
    {
        byte[] head = new byte[Http2FrameHeader.Size];
        try
        {
            if (await _stream.ReadAtLeastAsync(head, head.Length, false).AsTask().WaitAsync(TimeSpan.FromSeconds(15)) < head.Length)
            {
                return null;
            }

            Http2FrameHeader header = Http2FrameHeader.Read(head);
            byte[] payload = new byte[header.Length];
            await _stream.ReadExactlyAsync(payload).AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            return new Frame(header, payload);
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>Skips frames until one of this type.</summary>
    public async Task<Frame> ReadAsync(Http2FrameType type)
    {
        while (await ReadAsync() is { } frame)
        {
            if (frame.Type == type)
            {
                return frame;
            }
        }

        Assert.Fail($"the connection ended without a {type} frame");
        return null!;
    }

    /// <summary>Reads the response on one stream. Other streams must be silent.</summary>
    public async Task<(string Head, string Body)> ReadResponseAsync(int stream)
    {
        var lines = new Lines();
        var body = new StringBuilder();
        while (await ReadAsync() is { } frame)
        {
            if (frame.Header.StreamId != stream || frame.Type == Http2FrameType.WindowUpdate)
            {
                Assert.True(frame.Header.StreamId is 0 || frame.Header.StreamId == stream, $"unexpected {frame.Header}");
                Assert.NotEqual(Http2FrameType.GoAway, frame.Type);
                continue;
            }

            switch (frame.Type)
            {
                case Http2FrameType.Headers:
                    Assert.True(frame.Header.Has(Http2Flags.EndHeaders));
                    Assert.True(_decoder.TryDecode(frame.Payload, ref lines));
                    break;
                case Http2FrameType.Data:
                    body.Append(Encoding.Latin1.GetString(frame.Payload));
                    break;
                default:
                    return (lines.Text.ToString(), $"<{frame.Type} {frame.Error}>");
            }

            if (frame.Header.Has(Http2Flags.EndStream))
            {
                return (lines.Text.ToString(), body.ToString());
            }
        }

        return (lines.Text.ToString(), body + "<end>");
    }

    /// <summary>Reads to the end of the connection and returns the error of the GOAWAY frame.</summary>
    public async Task<Http2Error?> ReadGoAwayAsync()
    {
        Http2Error? error = null;
        while (await ReadAsync() is { } frame)
        {
            error = frame.Type == Http2FrameType.GoAway ? frame.Error : error;
        }

        return error;
    }

    private sealed class Lines : IHeaderSink
    {
        public StringBuilder Text { get; } = new();

        public void OnHeader(scoped ReadOnlySpan<byte> name, scoped ReadOnlySpan<byte> value) =>
            Text.Append(Encoding.Latin1.GetString(name)).Append(": ").Append(Encoding.Latin1.GetString(value)).Append('\n');
    }
}
