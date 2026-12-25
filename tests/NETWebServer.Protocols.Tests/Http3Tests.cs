using System.Text;
using NETWebServer.Core;
using NETWebServer.Protocols.Http2;

namespace NETWebServer.Protocols.Http3.Tests;

public class Http3Tests
{
    private sealed class Lines : IHeaderSink
    {
        public List<string> All { get; } = [];

        public void OnHeader(scoped ReadOnlySpan<byte> name, scoped ReadOnlySpan<byte> value) =>
            All.Add($"{Encoding.Latin1.GetString(name)}: {Encoding.Latin1.GetString(value)}");
    }

    private static byte[] Hex(string hex) => Convert.FromHexString(hex.Replace(" ", "", StringComparison.Ordinal));

    private static string? Decode(byte[] block)
    {
        var lines = new Lines();
        return QpackDecoder.TryDecode(block, ref lines) ? string.Join('|', lines.All) : null;
    }

    // RFC 9000, appendix A.1.
    [Theory]
    [InlineData("c2197c5eff14e88c", 151288809941952652)]
    [InlineData("9d7f3e7d", 494878333)]
    [InlineData("7bbd", 15293)]
    [InlineData("25", 37)]
    public void Reads_and_writes_the_numbers_of_the_standard(string hex, long value)
    {
        byte[] bytes = Hex(hex);
        Assert.Equal(bytes.Length, QuicInteger.Read(bytes, out long read));
        Assert.Equal(value, read);
        Assert.Equal(0, QuicInteger.Read(bytes.AsSpan(0, bytes.Length - 1), out _));
        byte[] written = new byte[8];
        Assert.Equal(bytes, written[..QuicInteger.Write(written, value)]);
    }

    [Fact]
    public void Reads_a_number_that_is_longer_than_needed()
    {
        Assert.Equal(2, QuicInteger.Read(Hex("4025"), out long value));
        Assert.Equal(37, value);
    }

    // RFC 9204, appendix B.1.
    [Fact]
    public void Decodes_the_block_of_the_standard() => Assert.Equal(":path: /index.html", Decode(Hex("0000 510b 2f69 6e64 6578 2e68 746d 6c")));

    [Theory]
    [InlineData("")]
    [InlineData("00")]
    [InlineData("0100 80")] // needs an entry of the table
    [InlineData("0080")] // a negative distance
    [InlineData("0000 80")] // an entry of the table by its number
    [InlineData("0000 10")] // and by its number from the end
    [InlineData("0000 4000")] // a name from the table
    [InlineData("0000 0000")]
    [InlineData("0000 ff24")] // 99 is behind the last fixed entry
    [InlineData("0000 5f54 00")]
    [InlineData("0000 510b 2f69")] // cut off
    [InlineData("0000 51")]
    [InlineData("0000 2000")] // an empty name
    [InlineData("0000 5181 00")] // padding that is not made of ones
    [InlineData("0000 51ff ffff ffff ffff 7f")] // a length without an end
    public void Refuses_a_broken_block(string hex) => Assert.Null(Decode(Hex(hex)));

    [Fact]
    public void Writes_what_it_can_read()
    {
        byte[] buffer = new byte[4096];
        var writer = new ByteWriter(buffer);
        QpackEncoder.Begin(ref writer);
        QpackEncoder.WriteStatus(ref writer, 200);
        Assert.Equal(3, writer.Length);
        QpackEncoder.WriteStatus(ref writer, 418);
        QpackEncoder.Write(ref writer, "Content-Type"u8, "text/html; charset=utf-8"u8);
        QpackEncoder.Write(ref writer, "content-type"u8, "text/x"u8);
        QpackEncoder.Write(ref writer, "Set-Cookie"u8, "a=b"u8, isSecret: true);
        QpackEncoder.Write(ref writer, "X-Other"u8, new byte[300].Select(_ => (byte)'z').ToArray());
        QpackEncoder.Write(ref writer, "x-secret"u8, ""u8, isSecret: true);
        QpackEncoder.Write(ref writer, Encoding.ASCII.GetBytes(new string('N', 200)), "\u00ff"u8);
        Assert.False(writer.Truncated);
        Assert.Equal(
            $":status: 200|:status: 418|content-type: text/html; charset=utf-8|content-type: text/x|set-cookie: a=b|x-other: {new string('z', 300)}|x-secret: |{new string('n', 200)}: \u00c3\u00bf",
            Decode(writer.Written.ToArray()));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("0640ff", true)]
    [InlineData("0640ff 0100 0700 21 05", true)] // an unknown one
    [InlineData("0605 0605", false)]
    [InlineData("0201", false)]
    [InlineData("0501", false)]
    [InlineData("06", false)]
    [InlineData("0640", false)]
    public void Checks_settings(string hex, bool valid) => Assert.Equal(valid, Http3Settings.IsValid(Hex(hex)));

    [Fact]
    public void Writes_its_own_settings()
    {
        byte[] start = new byte[32];
        int length = Http3Settings.WriteControlStream(start, 32768);
        Assert.Equal(0, start[0]);
        int size = Http3FrameHeader.Read(start.AsSpan(1), out Http3FrameHeader frame);
        Assert.Equal(Http3FrameType.Settings, frame.Type);
        Assert.Equal(length - 1 - size, frame.Length);
        Assert.True(Http3Settings.IsValid(start.AsSpan(1 + size, (int)frame.Length)));
    }

    [Fact]
    public void Allows_only_what_makes_sense_without_a_table()
    {
        Assert.True(QpackStreams.IsValidForEncoder(Hex("2020")));
        Assert.False(QpackStreams.IsValidForEncoder(Hex("3f01")));
        Assert.False(QpackStreams.IsValidForEncoder(Hex("c1 00")));
        var streams = new QpackStreams();
        Assert.True(streams.IsValidForDecoder(Hex("44 7f 85")));
        Assert.True(streams.IsValidForDecoder(Hex("01 40")));
        Assert.False(streams.IsValidForDecoder(Hex("84"))); // a block that used the table was read
        Assert.False(new QpackStreams().IsValidForDecoder(Hex("01"))); // entries were stored
        Assert.False(new QpackStreams().IsValidForDecoder(Hex("7f ffffffffffffffffffff")));
    }
}
