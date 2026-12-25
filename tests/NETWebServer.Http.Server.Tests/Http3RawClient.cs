#pragma warning disable CA1416 // The tests that use it are skipped where QUIC does not exist.
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using NETWebServer.Core;
using NETWebServer.Protocols.Http3;

namespace NETWebServer.Http.Server.Tests;

/// <summary>Sends any frames on any streams, also those that no real client would send.</summary>
internal sealed class Http3RawClient(QuicConnection connection) : IAsyncDisposable
{
    public QuicConnection Connection => connection;

    /// <param name="server">The server.</param>
    /// <param name="control">What the control stream starts with, after its type, or null for no such stream.</param>
    /// <param name="certificate">The certificate of the client.</param>
    public static async Task<Http3RawClient> ConnectAsync(TestServer server, string? control = "0400", X509Certificate2? certificate = null)
    {
        QuicConnection connection = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
        {
            RemoteEndPoint = server.QuicListener!.Address,
            DefaultCloseErrorCode = 0x100,
            DefaultStreamErrorCode = 0x10C,
            MaxInboundUnidirectionalStreams = 3,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                ApplicationProtocols = [new SslApplicationProtocol("h3")],
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
                ClientCertificates = certificate is null ? null : [certificate],
            },
        });
        var client = new Http3RawClient(connection);
        if (control is not null)
        {
            _ = await client.OpenAsync(Hex("00" + control), end: false, QuicStreamType.Unidirectional);
        }

        return client;
    }

    public async ValueTask DisposeAsync() => await connection.DisposeAsync();

    public static byte[] Hex(string hex) => Convert.FromHexString(hex.Replace(" ", "", StringComparison.Ordinal));

    public static byte[] Frame(long type, params byte[] payload)
    {
        byte[] frame = new byte[16 + payload.Length];
        int length = new Http3FrameHeader((Http3FrameType)type, payload.Length).Write(frame);
        payload.CopyTo(frame, length);
        return frame[..(length + payload.Length)];
    }

    /// <summary>A HEADERS frame from lines such as <c>:path: /</c>.</summary>
    public static byte[] Headers(params string[] lines)
    {
        var writer = new ByteWriter(new byte[100_000]);
        QpackEncoder.Begin(ref writer);
        foreach (string line in lines)
        {
            int colon = line.IndexOf(": ", 1, StringComparison.Ordinal);
            QpackEncoder.Write(ref writer, Encoding.Latin1.GetBytes(line[..colon]), Encoding.Latin1.GetBytes(line[(colon + 2)..]));
        }

        return Frame(1, writer.Written.ToArray());
    }

    public static byte[] Request(string path, string method = "GET", params string[] more) =>
        Headers([$":method: {method}", ":scheme: https", ":authority: localhost", $":path: {path}", .. more]);

    public async Task<QuicStream> OpenAsync(byte[] bytes, bool end = true, QuicStreamType type = QuicStreamType.Bidirectional)
    {
        QuicStream stream = await connection.OpenOutboundStreamAsync(type);
        await stream.WriteAsync(bytes, end);
        return stream;
    }

    /// <summary>Reads a complete response: its headers and trailers as lines, and its body.</summary>
    public static async Task<(string Head, string Body)> ReadAsync(QuicStream stream)
    {
        var all = new MemoryStream();
        await stream.CopyToAsync(all);
        byte[] rest = all.ToArray();
        var head = new StringBuilder();
        var body = new StringBuilder();
        while (rest.Length > 0)
        {
            int size = Http3FrameHeader.Read(rest, out Http3FrameHeader frame);
            byte[] payload = rest[size..(size + (int)frame.Length)];
            rest = rest[(size + payload.Length)..];
            if (frame.Type == Http3FrameType.Data)
            {
                body.Append(Encoding.Latin1.GetString(payload));
                continue;
            }

            Assert.Equal(Http3FrameType.Headers, frame.Type);
            var lines = new Lines(head);
            Assert.True(QpackDecoder.TryDecode(payload, ref lines));
        }

        return (head.ToString(), body.ToString());
    }

    public async Task<(string Head, string Body)> ExchangeAsync(byte[] request)
    {
        await using QuicStream stream = await OpenAsync(request);
        return await ReadAsync(stream);
    }

    /// <summary>Waits until the server ends the connection, and returns the reason.</summary>
    public async Task<Http3Error> ReadCloseAsync()
    {
        try
        {
            while (true)
            {
                await using QuicStream stream = await connection.AcceptInboundStreamAsync();
            }
        }
        catch (QuicException e)
        {
            Assert.Equal(QuicError.ConnectionAborted, e.QuicError);
            return (Http3Error)e.ApplicationErrorCode!.Value;
        }
    }

    /// <summary>Waits until the server resets the stream, and returns the reason.</summary>
    public static async Task<Http3Error> ReadResetAsync(QuicStream stream)
    {
        QuicException e = await Assert.ThrowsAsync<QuicException>(() => ReadAsync(stream));
        Assert.Equal(QuicError.StreamAborted, e.QuicError);
        return (Http3Error)e.ApplicationErrorCode!.Value;
    }

    private readonly struct Lines(StringBuilder text) : Protocols.Http2.IHeaderSink
    {
        public void OnHeader(scoped ReadOnlySpan<byte> name, scoped ReadOnlySpan<byte> value) =>
            text.Append(Encoding.Latin1.GetString(name)).Append(": ").Append(Encoding.Latin1.GetString(value)).Append('\n');
    }
}
