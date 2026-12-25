using System.Buffers.Binary;
using System.Text;
using NETWebServer.Protocols.Cgi;

namespace NETWebServer.Protocols.Tests;

public sealed class CgiTests
{
    private static byte[] Encode(CgiProtocol protocol, int size, params (string Name, string Value)[] parameters)
    {
        byte[] buffer = new byte[size];
        var encoder = new CgiEncoder(buffer, protocol);
        foreach ((string name, string value) in parameters)
        {
            encoder.Add(Encoding.ASCII.GetBytes(name), Encoding.ASCII.GetBytes(value));
        }

        Range range = encoder.Finish(5, 7);
        return encoder.IsFull ? [] : buffer[range];
    }

    [Fact]
    public void Writes_fastcgi()
    {
        byte[] bytes = Encode(CgiProtocol.FastCgi, 256, ("A", "xy"), ("LONG", ""));
        byte[] expected =
        [
            1, 1, 0, 1, 0, 8, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0,
            1, 4, 0, 1, 0, 23, 0, 0,
            0x80, 0, 0, 1, 0x80, 0, 0, 2, .. "Axy"u8,
            0x80, 0, 0, 4, 0x80, 0, 0, 0, .. "LONG"u8,
            1, 4, 0, 1, 0, 0, 0, 0,
        ];
        Assert.Equal(expected, bytes);
    }

    [Fact]
    public void Writes_uwsgi()
    {
        byte[] bytes = Encode(CgiProtocol.Uwsgi, 256, ("A", "xy"), ("B", ""));
        Assert.Equal([5, 12, 0, 7, 1, 0, .. "A"u8, 2, 0, .. "xy"u8, 1, 0, .. "B"u8, 0, 0], bytes);
    }

    [Fact]
    public void Writes_scgi() =>
        Assert.Equal("24:CONTENT_LENGTH\00\0SCGI\01\0,", Encoding.ASCII.GetString(Encode(CgiProtocol.Scgi, 256, ("CONTENT_LENGTH", "0"), ("SCGI", "1"))));

    [Theory]
    [InlineData(CgiProtocol.FastCgi)]
    [InlineData(CgiProtocol.Uwsgi)]
    [InlineData(CgiProtocol.Scgi)]
    public void A_request_that_does_not_fit_is_never_cut(CgiProtocol protocol)
    {
        int needed = Enumerable.Range(0, 200).First(size => Encode(protocol, size, ("NAME", "value"), ("OTHER", "x")).Length > 0);
        byte[] whole = Encode(protocol, 256, ("NAME", "value"), ("OTHER", "x"));
        Assert.Equal(whole, Encode(protocol, needed, ("NAME", "value"), ("OTHER", "x")));
        Assert.True(needed >= whole.Length);
    }

    [Fact]
    public void A_value_can_be_given_up()
    {
        byte[] buffer = new byte[128];
        var encoder = new CgiEncoder(buffer, CgiProtocol.Scgi);
        encoder.BeginValue("GONE"u8);
        encoder.Add("A"u8, "b"u8);
        Assert.Equal("4:A\0b\0,", Encoding.ASCII.GetString(buffer[encoder.Finish()]));
    }

    private static byte[] Record(byte type, string data, byte padding = 0, ushort id = 1)
    {
        byte[] header = [1, type, 0, 0, 0, 0, padding, 0];
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(2), id);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(4), (ushort)data.Length);
        return [.. header, .. Encoding.Latin1.GetBytes(data), .. new byte[padding]];
    }

    private static (FastCgiStatus Status, string Output, string Errors) Decode(byte[] input, int step)
    {
        var decoder = new FastCgiDecoder();
        string output = "";
        string errors = "";
        for (int start = 0; start < input.Length; start += step)
        {
            ReadOnlySpan<byte> rest = input.AsSpan(start, Math.Min(step, input.Length - start));
            while (true)
            {
                FastCgiStatus status = decoder.Read(rest, out int consumed, out Range data);
                if (status == FastCgiStatus.Output)
                {
                    output += Encoding.Latin1.GetString(rest[data]);
                }
                else if (status == FastCgiStatus.ErrorText)
                {
                    errors += Encoding.Latin1.GetString(rest[data]);
                }
                else if (status != FastCgiStatus.NeedMore)
                {
                    return (status, output, errors);
                }
                else
                {
                    break;
                }

                rest = rest[consumed..];
            }
        }

        return (FastCgiStatus.NeedMore, output, errors);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(1000)]
    public void Reads_records_in_any_pieces(int step)
    {
        byte[] input = [.. Record(6, "one", 5), .. Record(7, "oops"), .. Record(6, ""), .. Record(6, "two", 255), .. Record(3, new string('\0', 8), 1)];
        Assert.Equal((FastCgiStatus.Done, "onetwo", "oops"), Decode(input, step));
    }

    [Fact]
    public void Refuses_records_that_do_not_belong_here()
    {
        Assert.Equal(FastCgiStatus.Error, Decode(Record(6, "x", id: 2), 100).Status);
        Assert.Equal(FastCgiStatus.Error, Decode(Record(5, "x"), 100).Status);
        Assert.Equal(FastCgiStatus.Error, Decode(Record(3, "short"), 100).Status);
        Assert.Equal(FastCgiStatus.Error, Decode("HTTP/1.1 200 OK\r\n"u8.ToArray(), 100).Status);
        Assert.Equal(FastCgiStatus.Refused, Decode(Record(3, "\0\0\0\0\u0002\0\0\0"), 100).Status);
    }

    [Theory]
    [InlineData("/page?a=b", "/page?a=b")]
    [InlineData("a b\r\nset x", "a%20b%0D%0Aset%20x")]
    [InlineData("100%", "100%25")]
    public void Keys_cannot_start_another_command(string value, string expected) =>
        Assert.Equal(expected, Encoding.ASCII.GetString(MemcachedReply.MakeKey(Encoding.ASCII.GetBytes(value))));

    [Fact]
    public void Long_keys_become_hashes()
    {
        byte[] a = MemcachedReply.MakeKey(Encoding.ASCII.GetBytes(new string('a', 251)));
        byte[] b = MemcachedReply.MakeKey(Encoding.ASCII.GetBytes(new string('a', 252)));
        Assert.StartsWith("sha256-", Encoding.ASCII.GetString(a), StringComparison.Ordinal);
        Assert.Equal(71, a.Length);
        Assert.NotEqual(a, b);
        Assert.Equal(250, MemcachedReply.MakeKey(new string('a', 250).Select(c => (byte)c).ToArray()).Length);
    }

    [Theory]
    [InlineData("VALUE k 2 10\r\n", MemcachedStatus.Found)]
    [InlineData("END\r\n", MemcachedStatus.NotFound)]
    [InlineData("VALUE k 2 1", MemcachedStatus.NeedMore)]
    [InlineData("VALUE other 0 5\r\n", MemcachedStatus.Error)]
    [InlineData("VALUE k 0 -5\r\n", MemcachedStatus.Error)]
    [InlineData("VALUE k 0 5 7\r\n", MemcachedStatus.Error)]
    [InlineData("VALUE k 0\r\n", MemcachedStatus.Error)]
    [InlineData("SERVER_ERROR busy\r\n", MemcachedStatus.Error)]
    public void Reads_the_first_line_of_an_answer(string line, MemcachedStatus expected) =>
        Assert.Equal(expected, MemcachedReply.Read(Encoding.ASCII.GetBytes(line), "k"u8, out _, out _, out _));
}
