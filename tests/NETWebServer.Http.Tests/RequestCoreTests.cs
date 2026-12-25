using System.Net;
using System.Text;
using NETWebServer.Net;
using NETWebServer.Protocols.Http1;
using RangeResult = NETWebServer.Http.Conditional.RangeResult;

namespace NETWebServer.Http.Tests;

public class ByteRegexTests
{
    [Theory]
    [InlineData("^/a/(.*)$", "/a/b", "b")]
    [InlineData("^/(?<x>[a-z]+)/([0-9]+)$", "/ab/12", "ab|12")]
    [InlineData("^/(?P<x>.)(.)(?<y>.)(.)$", "/1234", "1|2|3|4")]
    [InlineData(@"^/\((.)[(](.)[]()](.)$", "/(a(b)c", "a|b|c")]
    [InlineData("^/(?:a|(b))(?=c)(.)", "/bc", "b|c")]
    [InlineData("^/((?:é)+)$", "/éé", "éé")]
    [InlineData("^/(..)$", "/é", "é")]
    [InlineData("^/x$", "/x", "")]
    public void Numbers_groups_from_left_to_right(string pattern, string input, string expected)
    {
        ByteRegex regex = ByteRegex.Create(pattern, false, out _)!;
        FakeExchange exchange = FakeExchange.For("/");
        using var config = new HttpConfigTests();
        exchange.Server = config.BuildServer("");
        Assert.True(regex.Match(exchange, Encoding.UTF8.GetBytes(input), [.. Enumerable.Range(0, regex.GroupNames.Count())]));
        var groups = new List<string>();
        Span<byte> buffer = new byte[100];
        for (int i = 0; i < regex.GroupCount; i++)
        {
            var writer = new Core.ByteWriter(buffer);
            exchange.WriteCapture(i, ref writer);
            groups.Add(Encoding.UTF8.GetString(writer.Written));
        }

        Assert.Equal(expected, string.Join('|', groups));
    }

    [Fact]
    public void A_pattern_that_explodes_is_harmless()
    {
        ByteRegex linear = ByteRegex.Create("^(a+)+$", false, out _)!;
        Assert.False(linear.Backtracks);
        Assert.False(linear.IsMatch(Encoding.ASCII.GetBytes(new string('a', 5000) + "!")));

        ByteRegex slow = ByteRegex.Create("^(a+)+(?!b)$", false, out _)!;
        Assert.True(slow.Backtracks);
        Assert.Throws<HttpFailure>(() => slow.IsMatch(Encoding.ASCII.GetBytes(new string('a', 5000) + "!")));
    }
}

public class ConditionalTests
{
    [Theory]
    [InlineData("bytes=0-0", 0, 1)]
    [InlineData("bytes=0-", 0, 10)]
    [InlineData("bytes=5-100", 5, 5)]
    [InlineData("BYTES=9-9", 9, 1)]
    [InlineData("bytes=-3", 7, 3)]
    [InlineData("bytes=-30", 0, 10)]
    public void Reads_ranges(string value, long start, long count)
    {
        Assert.Equal(RangeResult.Valid, Conditional.ParseRange(Encoding.ASCII.GetBytes(value), 10, out long foundStart, out long foundCount));
        Assert.Equal((start, count), (foundStart, foundCount));
    }

    [Theory]
    [InlineData("bytes=10-", RangeResult.OutOfReach)]
    [InlineData("bytes=-0", RangeResult.OutOfReach)]
    [InlineData("bytes=5-4", RangeResult.Ignore)]
    [InlineData("bytes=0-1,3-4", RangeResult.Ignore)]
    [InlineData("bytes=", RangeResult.Ignore)]
    [InlineData("bytes=-", RangeResult.Ignore)]
    [InlineData("bytes=a-b", RangeResult.Ignore)]
    [InlineData("bytes=+1-2", RangeResult.Ignore)]
    [InlineData("lines=1-2", RangeResult.Ignore)]
    [InlineData("bytes=99999999999999999999-", RangeResult.Ignore)]
    internal void Refuses_other_ranges(string value, RangeResult expected) =>
        Assert.Equal(expected, Conditional.ParseRange(Encoding.ASCII.GetBytes(value), 10, out _, out _));

    [Theory]
    [InlineData("\"a\"", "\"a\"", true, true)]
    [InlineData("\"b\", \"a\"", "\"a\"", true, true)]
    [InlineData("W/\"a\"", "\"a\"", true, false)]
    [InlineData("\"a\"", "W/\"a\"", true, false)]
    [InlineData("*", "\"a\"", true, true)]
    [InlineData("\"x,\\\"\", \"b\"", "\"a\"", false, false)]
    [InlineData("a", "\"a\"", false, false)]
    [InlineData("\"a", "\"a\"", false, false)]
    public void Compares_entity_tags(string list, string tag, bool weak, bool strong)
    {
        Assert.Equal(weak, Conditional.Matches(Encoding.ASCII.GetBytes(list), Encoding.ASCII.GetBytes(tag), weak: true));
        Assert.Equal(strong, Conditional.Matches(Encoding.ASCII.GetBytes(list), Encoding.ASCII.GetBytes(tag), weak: false));
    }

    [Theory]
    [InlineData("Sun, 06 Nov 1994 08:49:37 GMT")]
    [InlineData("Sunday, 06-Nov-94 08:49:37 GMT")]
    [InlineData("Sun Nov  6 08:49:37 1994")]
    public void Reads_the_three_date_formats(string date)
    {
        Assert.True(HttpDate.TryParse(Encoding.ASCII.GetBytes(date), DateTimeOffset.UtcNow.ToUnixTimeSeconds(), out long seconds));
        Assert.Equal(784111777, seconds);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(49)]
    [InlineData(51)]
    public void Two_digits_of_a_year_are_at_most_50_years_ahead(int years)
    {
        DateTime date = DateTime.UtcNow.Date.AddYears(years);
        Assert.True(HttpDate.TryParse(Encoding.ASCII.GetBytes(date.ToString("dddd, dd-MMM-yy HH:mm:ss 'GMT'", System.Globalization.CultureInfo.InvariantCulture)), DateTimeOffset.UtcNow.ToUnixTimeSeconds(), out long seconds));
        Assert.Equal(years > 50 ? date.AddYears(-100) : date, DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime);
    }

    [Theory]
    [InlineData(200, "Last-Modified")]
    [InlineData(304, "ETag", "If-None-Match", "\"t\"")]
    [InlineData(200, "ETag", "If-None-Match", "\"u\"", "If-Modified-Since", "Sun, 06 Nov 1994 08:49:37 GMT")]
    [InlineData(304, "ETag", "If-Modified-Since", "Sun, 06 Nov 1994 08:49:37 GMT")]
    [InlineData(200, "ETag", "If-Modified-Since", "Sun, 06 Nov 1994 08:49:36 GMT")]
    [InlineData(412, "", "If-Match", "\"u\"")]
    [InlineData(412, "", "If-Unmodified-Since", "Sun, 06 Nov 1994 08:49:36 GMT")]
    [InlineData(206, "Content-Range: bytes 2-3/10\r\n", "Range", "bytes=2-3")]
    [InlineData(206, "Content-Range", "Range", "bytes=2-3", "If-Range", "\"t\"")]
    [InlineData(200, "Accept-Ranges", "Range", "bytes=2-3", "If-Range", "\"u\"")]
    [InlineData(200, "Accept-Ranges", "Range", "bytes=2-3", "If-Range", "W/\"t\"")]
    [InlineData(416, "Content-Range: bytes */10\r\n", "Range", "bytes=20-30")]
    [InlineData(304, "ETag", "Range", "bytes=20-30", "If-None-Match", "\"t\"")]
    public void Answers_conditional_requests(int status, string header, params string[] headers)
    {
        FakeExchange exchange = FakeExchange.For("/", [.. headers.Chunk(2).Select(h => (h[0], h[1]))]);
        exchange.Status = 200;
        exchange.LastModified = 784111777;
        exchange.ETag = "\"t\""u8.ToArray();
        exchange.ContentLength = 10;
        exchange.AcceptsRanges = true;
        exchange.PrepareHead();
        Assert.Equal(status, exchange.Status);
        Assert.Contains(header, exchange.ResponseHead, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("gzip", true, false)]
    [InlineData("br;q=0.5, GZIP;q=0", false, true)]
    [InlineData("*", true, true)]
    [InlineData("*;q=0, br", false, true)]
    [InlineData("gzip;q=x", false, false)]
    [InlineData("gzip;q=0.000", false, false)]
    [InlineData("identity", false, false)]
    [InlineData("", false, false)]
    public void Reads_accepted_encodings(string value, bool gzip, bool brotli) =>
        Assert.Equal(new AcceptedEncodings(gzip, brotli), AcceptedEncodings.Parse(Encoding.ASCII.GetBytes(value)));
}

public class LookupTests
{
    [Fact]
    public void Host_names_are_found_in_the_order_of_nginx()
    {
        var names = new HostNames<string>();
        foreach (string name in (string[])["~^r.*\\.net$", "*.example.com", "*.b.example.com", "www.example.*", "www.example.com", ".both.org"])
        {
            Assert.True(names.Add(HostName.Parse(name, out _)!, name));
        }

        string? Find(string host) => names.Find(Encoding.ASCII.GetBytes(host), null);
        Assert.Equal("www.example.com", Find("WWW.example.com"));
        Assert.Equal("*.example.com", Find("a.example.com"));
        Assert.Equal("*.b.example.com", Find("a.b.example.com"));
        Assert.Equal("*.b.example.com", Find("x.a.b.example.com."));
        Assert.Equal("www.example.*", Find("www.example.co.uk"));
        Assert.Equal(".both.org", Find("both.org"));
        Assert.Equal(".both.org", Find("a.both.org"));
        Assert.Equal("~^r.*\\.net$", Find("Red.net"));
        Assert.Null(Find("example.com"));
        Assert.Null(Find("notexample.com"));
        Assert.Null(Find(""));
        Assert.False(names.Add(HostName.Parse("both.org", out _)!, "other"));
    }

    [Theory]
    [InlineData("10.1.2.3", "ten-one")]
    [InlineData("10.2.2.3", "ten")]
    [InlineData("10.1.2.4", "exact")]
    [InlineData("11.0.0.0", "all")]
    [InlineData("2001:db8::1", "six")]
    [InlineData("::ffff:10.1.2.4", "exact")]
    [InlineData("2001:db9::1", "all")]
    public void The_smallest_network_wins(string address, string expected)
    {
        var table = new AddressTable<string>();
        foreach ((string range, string value) in (IEnumerable<(string, string)>)[("10.0.0.0/8", "ten"), ("10.1.0.0/16", "ten-one"), ("10.1.2.4", "exact"), ("all", "all"), ("2001:db8::/32", "six")])
        {
            Assert.All(AddressRange.Parse(range, out _), r => Assert.True(table.Add(r, value)));
        }

        Assert.True(table.TryFind(ClientAddress.From(new IPEndPoint(IPAddress.Parse(address), 1)), out string? found));
        Assert.Equal(expected, found);
    }

    [Fact]
    public void All_ipv6_addresses_are_not_all_addresses()
    {
        var table = new AddressTable<string>();
        table.Add(AddressRange.Parse("::/0", out _)[0], "six");
        Assert.False(table.TryFind(ClientAddress.From(new IPEndPoint(IPAddress.Loopback, 1)), out _));
        Assert.True(table.TryFind(ClientAddress.From(new IPEndPoint(IPAddress.IPv6Loopback, 1)), out _));
    }

    [Theory]
    [InlineData("10.1")]
    [InlineData("10.0.0.0/33")]
    [InlineData("10.0.0.0/-1")]
    [InlineData("::1/129")]
    [InlineData("fe80::1%eth0")]
    [InlineData("x")]
    public void Invalid_networks_are_refused(string text) => Assert.Empty(AddressRange.Parse(text, out _));
}
