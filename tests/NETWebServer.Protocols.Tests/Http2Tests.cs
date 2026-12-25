using System.Text;
using NETWebServer.Core;

namespace NETWebServer.Protocols.Http2.Tests;

public class Http2Tests
{
    private sealed class Lines : IHeaderSink
    {
        public List<string> All { get; } = [];

        public void OnHeader(scoped ReadOnlySpan<byte> name, scoped ReadOnlySpan<byte> value) =>
            All.Add($"{Encoding.Latin1.GetString(name)}: {Encoding.Latin1.GetString(value)}");
    }

    private static string? Decode(HpackDecoder decoder, string hex) => Decode(decoder, Convert.FromHexString(hex.Replace(" ", "", StringComparison.Ordinal)));

    private static string? Decode(HpackDecoder decoder, byte[] block)
    {
        var lines = new Lines();
        return decoder.TryDecode(block, ref lines) ? string.Join('|', lines.All) : null;
    }

    // RFC 7541, appendix C.4: the same requests twice, to use the table.
    [Fact]
    public void Decodes_the_requests_of_the_standard()
    {
        var decoder = new HpackDecoder();
        Assert.Equal(":method: GET|:scheme: http|:path: /|:authority: www.example.com",
            Decode(decoder, "8286 8441 8cf1 e3c2 e5f2 3a6b a0ab 90f4 ff"));
        Assert.Equal(":method: GET|:scheme: http|:path: /|:authority: www.example.com|cache-control: no-cache",
            Decode(decoder, "8286 84be 5886 a8eb 1064 9cbf"));
        Assert.Equal(":method: GET|:scheme: https|:path: /index.html|:authority: www.example.com|custom-key: custom-value",
            Decode(decoder, "8287 85bf 4088 25a8 49e9 5ba9 7d7f 8925 a849 e95b b8e8 b4bf"));
    }

    // RFC 7541, appendix C.6: a table of 256 bytes, so that entries are dropped.
    [Fact]
    public void Decodes_the_responses_of_the_standard()
    {
        var decoder = new HpackDecoder(256);
        const string Rest = "cache-control: private|date: Mon, 21 Oct 2013 20:13:21 GMT|location: https://www.example.com";
        Assert.Equal(":status: 302|" + Rest, Decode(decoder,
            "4882 6402 5885 aec3 771a 4b61 96d0 7abe 9410 54d4 44a8 2005 9504 0b81 66e0 82a6 2d1b ff6e 919d 29ad 1718 63c7 8f0b 97c8 e9ae 82ae 43d3"));
        Assert.Equal(":status: 307|" + Rest, Decode(decoder, "4883 640e ffc1 c0bf"));
        Assert.Equal(":status: 200|cache-control: private|date: Mon, 21 Oct 2013 20:13:22 GMT|location: https://www.example.com|content-encoding: gzip|set-cookie: foo=ASDJKHQKBZXOQWEOPIUAXQWEOIU; max-age=3600; version=1",
            Decode(decoder, "88c1 6196 d07a be94 1054 d444 a820 0595 040b 8166 e084 a62d 1bff c05a 839b d9ab 77ad 94e7 821d d7f2 e6c7 b335 dfdf cd5b 3960 d5af 2708 7f36 72c1 ab27 0fb5 291f 9587 3160 65c0 03ed 4ee5 b106 3d50 07"));
    }

    [Theory]
    [InlineData("80")]                    // Entry zero does not exist
    [InlineData("be")]                    // Nor does the first of an empty table
    [InlineData("ffffffffffff7f")]        // A number that is far too large
    [InlineData("ff80")]                  // A number without its end
    [InlineData("3fe21f")]                // A table larger than allowed (4097)
    [InlineData("8220")]                  // A table size after a header
    [InlineData("0085")]                  // A string without its end
    [InlineData("000000")]                // No name
    [InlineData("000161")]                // No value
    [InlineData("00016182ffff")]          // Padding longer than seven bits
    [InlineData("0001618118")]            // Padding that is not all ones
    [InlineData("00016184ffffffff")]      // The end marker inside a string
    [InlineData("00016185fffffffc00")]
    public void Refuses_invalid_blocks(string hex) => Assert.Null(Decode(new HpackDecoder(), hex));

    [Fact]
    public void Dropping_the_table_forgets_its_entries()
    {
        var decoder = new HpackDecoder();
        Assert.Equal("a: b", Decode(decoder, "4001610162"));
        Assert.Equal("a: b", Decode(decoder, "be"));
        Assert.Equal("", Decode(decoder, "20"));
        Assert.Null(Decode(decoder, "be"));
    }

    [Fact]
    public void An_entry_that_does_not_fit_empties_the_table()
    {
        var decoder = new HpackDecoder(64);
        Assert.Equal("a: b", Decode(decoder, "4001610162"));
        Assert.Equal("a: " + new string('0', 40), Decode(decoder, "40016128" + string.Concat(Enumerable.Repeat("30", 40))));
        Assert.Null(Decode(decoder, "be"));
    }

    /// <summary>The names of new entries come from entries that are dropped or moved at the same moment.</summary>
    [Fact]
    public void The_table_stays_right_while_it_is_full()
    {
        var random = new Random(7);
        var decoder = new HpackDecoder(200);
        var expected = new List<(string Name, string Value)>();
        for (int i = 0; i < 20000; i++)
        {
            string value = new((char)('a' + i % 26), random.Next(0, 60));
            string name;
            byte[] start;
            if (expected.Count > 0 && random.Next(3) != 0)
            {
                int age = random.Next(expected.Count);
                name = expected[age].Name;
                start = [(byte)(0x40 | (62 + age))];
                if (62 + age >= 63)
                {
                    start = [0x7F, (byte)(62 + age - 63)];
                }
            }
            else
            {
                name = "n" + new string('x', random.Next(20)) + i % 10;
                start = [0x40, (byte)name.Length, .. Encoding.ASCII.GetBytes(name)];
            }

            Assert.Equal($"{name}: {value}", Decode(decoder, [.. start, (byte)value.Length, .. Encoding.ASCII.GetBytes(value)]));
            expected.Insert(0, (name, value));
            while (expected.Sum(e => e.Name.Length + e.Value.Length + 32) > 200)
            {
                expected.RemoveAt(expected.Count - 1);
            }

            for (int j = 0; j < expected.Count; j++)
            {
                Assert.Equal($"{expected[j].Name}: {expected[j].Value}", Decode(decoder, [(byte)(0x80 | (62 + j))]));
            }
        }
    }

    [Fact]
    public void Encodes_what_it_can_decode()
    {
        var random = new Random(3);
        byte[] buffer = new byte[8192];
        for (int i = 0; i < 5000; i++)
        {
            byte[] value = new byte[random.Next(300)];
            random.NextBytes(value);
            if (i % 2 == 0)
            {
                value = [.. value.Select(b => (byte)(' ' + b % 95))];
            }

            string name = (i % 5) switch { 0 => "Content-Type", 1 => "X-" + new string('Y', random.Next(200)), 2 => ":path", 3 => "Set-Cookie", _ => "vary" };
            var writer = new ByteWriter(buffer);
            HpackEncoder.WriteStatus(ref writer, 100 + i % 500);
            HpackEncoder.Write(ref writer, Encoding.ASCII.GetBytes(name), value, i % 3 == 0);
            Assert.False(writer.Truncated);
            Assert.Equal($":status: {100 + i % 500}|{name.ToLowerInvariant()}: {Encoding.Latin1.GetString(value)}", Decode(new HpackDecoder(), writer.Written.ToArray()));
        }
    }

    [Fact]
    public void Uses_the_fixed_table_for_whole_lines()
    {
        byte[] buffer = new byte[8];
        var writer = new ByteWriter(buffer);
        HpackEncoder.WriteStatus(ref writer, 404);
        HpackEncoder.Write(ref writer, ":method"u8, "POST"u8);
        HpackEncoder.Write(ref writer, ":scheme"u8, "https"u8);
        Assert.Equal([0x8D, 0x83, 0x87], writer.Written.ToArray());
    }

    [Fact]
    public void Says_when_the_buffer_is_too_small()
    {
        for (int size = 0; size < 12; size++)
        {
            var writer = new ByteWriter(new byte[size]);
            HpackEncoder.Write(ref writer, "x-long-name"u8, "aaaaaaaaaaaa"u8);
            Assert.True(writer.Truncated);
        }
    }

    [Fact]
    public void Random_blocks_do_no_harm()
    {
        var random = new Random(11);
        var decoder = new HpackDecoder(300);
        for (int i = 0; i < 200_000; i++)
        {
            byte[] block = new byte[random.Next(40)];
            random.NextBytes(block);
            _ = Decode(decoder, block);
        }
    }

    [Fact]
    public void Frame_headers_survive_a_round_trip()
    {
        byte[] bytes = new byte[Http2FrameHeader.Size];
        var header = new Http2FrameHeader(0x123456, Http2FrameType.Headers, Http2Flags.EndHeaders | Http2Flags.EndStream, 0x7ABCDEF1);
        header.Write(bytes);
        Assert.Equal("123456" + "01" + "05" + "7ABCDEF1", Convert.ToHexString(bytes));
        Assert.Equal(header, Http2FrameHeader.Read(bytes));

        // The highest bit has no meaning and is ignored.
        bytes[5] |= 0x80;
        Assert.Equal(header, Http2FrameHeader.Read(bytes));
    }
}
