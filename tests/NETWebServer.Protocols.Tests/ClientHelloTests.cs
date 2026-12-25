using System.Buffers.Binary;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;

namespace NETWebServer.Protocols.Preface.Tests;

public class ClientHelloTests
{
    private static byte[] Block(int lengthBytes, params byte[][] parts)
    {
        byte[] data = [.. parts.SelectMany(p => p)];
        byte[] length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        return [.. length[(4 - lengthBytes)..], .. data];
    }

    private static byte[] Extension(int type, byte[] data) => [(byte)(type >> 8), (byte)type, .. Block(2, data)];

    private static byte[] Name(string name) => Extension(0, Block(2, [0], Block(2, Encoding.UTF8.GetBytes(name))));

    private static byte[] Alpn(params string[] names) => Extension(16, Block(2, [.. names.Select(n => Block(1, Encoding.UTF8.GetBytes(n)))]));

    private static byte[] Message(params byte[][] extensions) =>
        [1, .. Block(3, [3, 3], new byte[32], Block(1, new byte[32]), Block(2, [0x13, 1]), Block(1, [0]), Block(2, extensions))];

    /// <summary>Puts a message into records of the given size.</summary>
    private static byte[] Records(byte[] message, int size = 16384) =>
        [.. message.Chunk(size).SelectMany(c => (byte[])[0x16, 3, 1, .. Block(2, c)])];

    private static ClientHelloStatus Parse(byte[] input, out string name, out string protocols, out int version)
    {
        ClientHelloStatus status = ClientHello.Parse(input, out ClientHello hello);
        name = Encoding.UTF8.GetString(hello.ServerName);
        protocols = Encoding.UTF8.GetString(hello.Protocols);
        version = hello.Version;
        return status;
    }

    private static ClientHelloStatus Parse(byte[] input) => Parse(input, out _, out _, out _);

    [Fact]
    public void Reads_a_message_however_it_is_split()
    {
        byte[] message = Message(Extension(0x0a0a, []), Name("Shop.example"), Alpn("h2", "http/1.1"), Extension(43, Block(1, [0x1a, 0x1a, 3, 4, 3, 3])));
        foreach (int size in (int[])[1, 2, 3, 4, 5, 50, 16384])
        {
            byte[] input = Records(message, size);
            Assert.Equal(ClientHelloStatus.Done, Parse([.. input, 0x17, 3, 3, 0, 1, 9], out string name, out string protocols, out int version));
            Assert.Equal(("Shop.example", "\u0002h2\u0008http/1.1", 0x0304), (name, protocols, version));
            for (int i = 0; i < input.Length; i++)
            {
                Assert.Equal(ClientHelloStatus.NeedMore, Parse(input[..i]));
            }
        }
    }

    [Fact]
    public async Task Reads_what_a_real_client_sends()
    {
        var first = new FirstWrite();
        using var tls = new SslStream(first);
        await Assert.ThrowsAnyAsync<Exception>(() => tls.AuthenticateAsClientAsync(
            new SslClientAuthenticationOptions { TargetHost = "real.example", EnabledSslProtocols = SslProtocols.Tls12, ApplicationProtocols = [SslApplicationProtocol.Http11] },
            TestContext.Current.CancellationToken));
        Assert.Equal(ClientHelloStatus.Done, Parse(first.Data, out string name, out string protocols, out int version));
        Assert.Equal(("real.example", "\u0008http/1.1", 0x0303), (name, protocols, version));
    }

    [Fact]
    public void Knows_other_protocols()
    {
        Assert.Equal(ClientHelloStatus.NeedMore, Parse([]));
        foreach (string text in (string[])["S", "SSH-2.0-OpenSSH\r\n", "GET / HTTP/1.1\r\n", "\u0016\u0001", "\u0080\u002e\u0001\u0003"])
        {
            Assert.Equal(ClientHelloStatus.NotTls, Parse(Encoding.Latin1.GetBytes(text)));
        }

        Assert.Equal(ClientHelloStatus.Done, Parse(Records(Message()), out string name, out string protocols, out int version));
        Assert.Equal(("", "", 0x0303), (name, protocols, version));
    }

    [Fact]
    public void Refuses_what_could_be_read_in_two_ways()
    {
        byte[] good = Message(Name("a.example"));
        byte[][] wrong =
        [
            Records(Message(Name("a.example"), Name("b.example"))),
            Records(Message(Alpn("h2"), Alpn("h2"))),
            Records(Message(Extension(43, Block(1, [3, 4])), Extension(43, Block(1, [3, 4])))),
            Records(Message(Name(""))),
            Records(Message(Name("a b"))),
            Records(Message(Name("a\0b"))),
            Records(Message(Name("ä.example"))),
            Records(Message(Name(new string('a', 256)))),
            Records(Message(Extension(0, []))),
            Records(Message(Extension(0, Block(2, [1], Block(2, [97]))))),
            Records(Message(Extension(0, Block(2, [0], Block(2, [97]), [0], Block(2, [98]))))),
            Records(Message(Extension(0, [.. Block(2, [0], Block(2, [97])), 0]))),
            Records(Message(Alpn(""))),
            Records(Message(Extension(16, Block(2, [5, 97])))),
            Records(Message(Extension(43, Block(1, [3])))),
            Records([.. good, 0]),
            Records([2, .. good[1..]]),
            Records([1, 0, 0, 3, 3, 3, 0]),
            Records([1, 1, 0, 0]),
            [0x16, 3, 1, 0, 0],
            [0x16, 3, 1, 0x40, 1],
            [.. Records(good, 10)[..15], 0x15, 3, 1, 0, 1, 0],
        ];
        for (int i = 0; i < wrong.Length; i++)
        {
            Assert.True(Parse(wrong[i]) == ClientHelloStatus.Error, $"number {i}");
        }

        // As long as it can be, and longer.
        Assert.Equal(ClientHelloStatus.Done, Parse(Records(Message(Name("a.example"), Extension(21, new byte[16000])))));
        Assert.Equal(ClientHelloStatus.Error, Parse(Records(Message(Name("a.example"), Extension(21, new byte[17000])))));
    }

    /// <summary>Keeps what is written first, and then ends the connection.</summary>
    private sealed class FirstWrite : MemoryStream
    {
        public byte[] Data { get; private set; } = [];

        public override void Write(ReadOnlySpan<byte> buffer) => Data = [.. Data, .. buffer];

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return default;
        }

        public override int Read(Span<byte> buffer) => 0;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => new(0);
    }
}
