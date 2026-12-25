using System.Text;

namespace NETWebServer.Protocols.Preface.Tests;

public class ProxyHeaderTests
{
    private static readonly byte[] Signature = [13, 10, 13, 10, 0, 13, 10, 0x51, 0x55, 0x49, 0x54, 10];

    private static ProxyHeaderStatus Parse(byte[] input, out int consumed, out ProxyEnd source, out ProxyEnd destination)
    {
        ProxyHeaderStatus status = ProxyHeader.Parse(input, out consumed, out source, out destination);
        int end = status == ProxyHeaderStatus.NeedMore ? input.Length : consumed;
        for (int i = 0; i < end; i++)
        {
            // A shorter start must never be taken for something complete.
            Assert.Contains(ProxyHeader.Parse(input.AsSpan(0, i), out _, out _, out _), (ProxyHeaderStatus[])[ProxyHeaderStatus.NeedMore, status == ProxyHeaderStatus.Error ? status : ProxyHeaderStatus.NeedMore]);
        }

        return status;
    }

    private static ProxyHeaderStatus Parse(string text) => Parse(Encoding.Latin1.GetBytes(text), out _, out _, out _);

    private static UInt128 V4(uint address) => ((UInt128)0xFFFF << 32) | address;

    [Fact]
    public void Reads_text()
    {
        const string Text = "PROXY TCP4 192.0.2.1 198.51.100.7 56324 443\r\n";
        ProxyHeaderStatus status = Parse(Encoding.ASCII.GetBytes(Text + "GET /"), out int consumed, out ProxyEnd source, out ProxyEnd destination);
        Assert.Equal(ProxyHeaderStatus.Done, status);
        Assert.Equal(Text.Length, consumed);
        Assert.Equal(new ProxyEnd(V4(0xC0000201), 56324), source);
        Assert.Equal(new ProxyEnd(V4(0xC6336407), 443), destination);

        Assert.Equal(ProxyHeaderStatus.Done, Parse(Encoding.ASCII.GetBytes("PROXY TCP6 2001:db8::1 ::1 1 2\r\n"), out _, out source, out _));
        Assert.Equal((UInt128)0x20010db8 << 96 | 1, source.Address);
    }

    [Theory]
    [InlineData("GET / HTTP/1.1\r\n")]
    [InlineData("PROXY TCP4 192.0.2.1 198.51.100.7 56324\r\n")]
    [InlineData("PROXY TCP4 192.0.2.1 198.51.100.7 56324 443 1\r\n")]
    [InlineData("PROXY TCP4 192.0.2.1 198.51.100.7 056324 443\r\n")]
    [InlineData("PROXY TCP4 192.0.2.1 198.51.100.7 70000 443\r\n")]
    [InlineData("PROXY TCP4 192.0.2.1  198.51.100.7 1 443\r\n")]
    [InlineData("PROXY TCP4 192.0.2 198.51.100.7 1 443\r\n")]
    [InlineData("PROXY TCP4 ::1 ::1 1 443\r\n")]
    [InlineData("PROXY TCP6 1.2.3.4 1.2.3.4 1 443\r\n")]
    [InlineData("PROXY TCP5 1.2.3.4 1.2.3.4 1 443\r\n")]
    [InlineData("PROXY TCP4 192.0.2.1 198.51.100.7 1 443\n")]
    [InlineData("PROXY TCP4 192.0.2.1 198.51.100.7 1 44300000000000000000000000000000000000000000000000000000000000000000000000000000000000\r\n")]
    public void Refuses_broken_text(string text) => Assert.NotEqual(ProxyHeaderStatus.Done, Parse(text));

    [Fact]
    public void Reads_binary()
    {
        byte[] input = [.. Signature, 0x21, 0x11, 0, 15, 192, 0, 2, 1, 198, 51, 100, 7, 0xDC, 4, 1, 187, 4, 0, 0, 9];
        Assert.Equal(ProxyHeaderStatus.Done, Parse(input, out int consumed, out ProxyEnd source, out ProxyEnd destination));
        Assert.Equal(input.Length - 1, consumed);
        Assert.Equal(new ProxyEnd(V4(0xC0000201), 56324), source);
        Assert.Equal(443, destination.Port);
    }

    [Fact]
    public void Reads_checks_without_an_address()
    {
        // The load balancer itself, when it tests whether the server is alive.
        Assert.Equal(ProxyHeaderStatus.Local, Parse([.. Signature, 0x20, 0, 0, 0], out int consumed, out _, out _));
        Assert.Equal(16, consumed);
        Assert.Equal(ProxyHeaderStatus.Local, Parse("PROXY UNKNOWN\r\n"));
    }

    [Fact]
    public void Refuses_broken_binary()
    {
        Assert.Equal(ProxyHeaderStatus.Error, Parse([.. Signature, 0x31, 0x11, 0, 12, .. new byte[12]], out _, out _, out _));
        Assert.Equal(ProxyHeaderStatus.Error, Parse([.. Signature, 0x22, 0x11, 0, 12, .. new byte[12]], out _, out _, out _));
        Assert.Equal(ProxyHeaderStatus.Error, Parse([.. Signature, 0x21, 0x11, 0, 11, .. new byte[11]], out _, out _, out _));
        Assert.Equal(ProxyHeaderStatus.Error, Parse([.. Signature, 0x21, 0x11, 0xFF, 0xFF, .. new byte[600]], out _, out _, out _));
    }

    [Fact]
    public void Survives_random_changes()
    {
        byte[][] seeds = [Encoding.ASCII.GetBytes("PROXY TCP4 192.0.2.1 198.51.100.7 56324 443\r\n"), [.. Signature, 0x21, 0x21, 0, 36, .. new byte[36]]];
        var random = new Random(1);
        for (int i = 0; i < 200_000; i++)
        {
            byte[] input = [.. seeds[i % 2]];
            for (int j = random.Next(1, 4); j > 0; j--)
            {
                input[random.Next(input.Length)] = (byte)random.Next(256);
            }

            ProxyHeaderStatus status = ProxyHeader.Parse(input.AsSpan(0, random.Next(input.Length + 1)), out int consumed, out _, out _);
            Assert.True(status is ProxyHeaderStatus.NeedMore or ProxyHeaderStatus.Error || consumed <= input.Length);
        }
    }
}
