using System.Text;
using NETWebServer.Fuzz;

namespace NETWebServer.Protocols.Http1.Tests;

public class RequestParserTests
{
    private readonly Http1RequestParser _parser = new(Http1Oracle.MaxHeaders);

    private ParseStatus Parse(string text) => Parse(Encoding.Latin1.GetBytes(text));

    private ParseStatus Parse(byte[] input)
    {
        int[] everyByte = [.. Enumerable.Range(0, input.Length)];
        Http1Checks.Head(input, _parser, everyByte);
        Http1Checks.Head(input, _parser, []);
        _parser.Reset();
        return _parser.Parse(input, Http1Oracle.MaxHead);
    }

    [Fact]
    public void Reads_a_browser_request()
    {
        const string Text = "GET /a/b?c=d HTTP/1.1\r\nHost: example.com:8080\r\nUser-Agent:  x y \t\r\nAccept: */*\r\nCookie: a=b; c=\"d\"\r\nX-Empty:\r\n\r\nrest";
        byte[] input = Encoding.Latin1.GetBytes(Text);
        Assert.Equal(ParseStatus.Done, Parse(input));
        Assert.Equal(Text.Length - 4, _parser.Consumed);
        Assert.Equal(HttpMethod.Get, _parser.Method);
        Assert.Equal("/a/b?c=d"u8, _parser.PathAndQuery.In(input));
        Assert.Equal("example.com:8080"u8, _parser.Host.In(input));
        Assert.Equal(5, _parser.Headers.Length);
        Assert.Equal(KnownHeader.UserAgent, _parser.Headers[1].Known);
        Assert.Equal("x y"u8, _parser.Headers[1].Value.In(input));
        Assert.Equal(0, _parser.Headers[4].Value.Length);
        Assert.True(_parser.KeepAlive);
        Assert.False(_parser.HasBody);
    }

    [Theory]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n", false)]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\nConnection: x, CLOSE ,\r\n\r\n", false)]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\nConnection: keep-alive\r\nConnection: close\r\n\r\n", false)]
    [InlineData("GET / HTTP/1.0\r\n\r\n", false)]
    [InlineData("GET / HTTP/1.0\r\nConnection: Keep-Alive\r\n\r\n", true)]
    public void Decides_keep_alive(string text, bool keepAlive)
    {
        Assert.Equal(ParseStatus.Done, Parse(text));
        Assert.Equal(keepAlive, _parser.KeepAlive);
    }

    [Theory]
    [InlineData("http://a.example/x?y", "/x?y", "a.example")]
    [InlineData("HTTPS://a.example", "", "a.example")]
    public void Reads_absolute_targets(string target, string path, string host)
    {
        byte[] input = Encoding.Latin1.GetBytes($"GET {target} HTTP/1.1\r\nHost: A.example\r\n\r\n");
        Assert.Equal(ParseStatus.Done, Parse(input));
        Assert.Equal(path, Encoding.Latin1.GetString(_parser.PathAndQuery.In(input)));
        Assert.Equal(host, Encoding.Latin1.GetString(_parser.Host.In(input)));
        Assert.Equal(target.StartsWith("HTTPS", StringComparison.Ordinal), _parser.TargetIsHttps);
    }

    // The refusals the parsing rules require, and known smuggling tricks.
    [Theory]
    [InlineData("GET / HTTP/1.1\nHost: a\r\n\r\n", Http1Error.BareLineFeed)]
    [InlineData("GET / HTTP/1.1\r\nHost: a\n\r\n", Http1Error.BareLineFeed)]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\n\n", Http1Error.BareLineFeed)]
    [InlineData("\n", Http1Error.BareLineFeed)]
    [InlineData("\r\n\r\n", Http1Error.InvalidRequestLine)]
    [InlineData("\x16\x03\x01\x02", Http1Error.InvalidMethod)]
    [InlineData("G(T / HTTP/1.1\r\n", Http1Error.InvalidMethod)]
    [InlineData(" GET / HTTP/1.1\r\n", Http1Error.InvalidMethod)]
    [InlineData("GET  / HTTP/1.1\r\n", Http1Error.InvalidTarget)]
    [InlineData("GET /  HTTP/1.1\r\n", Http1Error.InvalidTarget)]
    [InlineData("GET / x HTTP/1.1\r\n", Http1Error.InvalidTarget)]
    [InlineData("GET\t/ HTTP/1.1\r\n", Http1Error.InvalidMethod)]
    [InlineData("GET /\r\n", Http1Error.InvalidRequestLine)]
    [InlineData("GET\r\n", Http1Error.InvalidRequestLine)]
    [InlineData("GET / http/1.1\r\n", Http1Error.InvalidRequestLine)]
    [InlineData("GET / HTTP/1.1 \r\n", Http1Error.InvalidRequestLine)]
    [InlineData("GET / HTTP/1.2\r\n", Http1Error.UnsupportedVersion)]
    [InlineData("PRI * HTTP/2.0\r\n", Http1Error.UnsupportedVersion)]
    [InlineData("GET /a#b HTTP/1.1\r\n", Http1Error.InvalidTarget)]
    [InlineData("GET /\u00e9 HTTP/1.1\r\n", Http1Error.InvalidTarget)]
    [InlineData("GET /\0 HTTP/1.1\r\n", Http1Error.InvalidTarget)]
    [InlineData("GET a HTTP/1.1\r\n", Http1Error.InvalidTarget)]
    [InlineData("GET * HTTP/1.1\r\n", Http1Error.InvalidTarget)]
    [InlineData("GET http://u@a/ HTTP/1.1\r\n", Http1Error.InvalidTarget)]
    [InlineData("GET http:///x HTTP/1.1\r\n", Http1Error.InvalidTarget)]
    [InlineData("GET http://a?x HTTP/1.1\r\n", Http1Error.InvalidTarget)]
    [InlineData("CONNECT /x HTTP/1.1\r\n", Http1Error.InvalidTarget)]
    [InlineData("CONNECT a HTTP/1.1\r\n", Http1Error.InvalidTarget)]
    [InlineData("GET / HTTP/1.1\r\nHost : a\r\n", Http1Error.InvalidHeaderName)]
    [InlineData("GET / HTTP/1.1\r\nHost\r\n", Http1Error.InvalidHeaderName)]
    [InlineData("GET / HTTP/1.1\r\n: a\r\n", Http1Error.InvalidHeaderName)]
    [InlineData("GET / HTTP/1.1\r\nX: a\r\n b\r\n", Http1Error.HeaderLineFolding)]
    [InlineData("GET / HTTP/1.1\r\n Host: a\r\n", Http1Error.HeaderLineFolding)]
    [InlineData("GET / HTTP/1.1\r\nX: a\rb\r\n", Http1Error.InvalidHeaderValue)]
    [InlineData("GET / HTTP/1.1\r\nX: a\0\r\n", Http1Error.InvalidHeaderValue)]
    [InlineData("GET / HTTP/1.1\r\nX: a\r\r\n", Http1Error.InvalidHeaderValue)]
    [InlineData("GET / HTTP/1.1\r\nX: \x7f\r\n", Http1Error.InvalidHeaderValue)]
    [InlineData("GET / HTTP/1.1\r\n\r\n", Http1Error.MissingHost)]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\nhost: a\r\n", Http1Error.DuplicateHost)]
    [InlineData("GET / HTTP/1.1\r\nHost:\r\n", Http1Error.InvalidHost)]
    [InlineData("GET / HTTP/1.1\r\nHost: a, b\r\n", Http1Error.InvalidHost)]
    [InlineData("GET / HTTP/1.1\r\nHost: a:0\r\n", Http1Error.InvalidHost)]
    [InlineData("GET / HTTP/1.1\r\nHost: a:65536\r\n", Http1Error.InvalidHost)]
    [InlineData("GET / HTTP/1.1\r\nHost: a/b\r\n", Http1Error.InvalidHost)]
    [InlineData("GET / HTTP/1.1\r\nHost: a..b\r\n", Http1Error.InvalidHost)]
    [InlineData("GET / HTTP/1.1\r\nHost: [::1\r\n", Http1Error.InvalidHost)]
    [InlineData("GET http://a/ HTTP/1.1\r\nHost: b\r\n\r\n", Http1Error.HostMismatch)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nContent-Length: +1\r\n", Http1Error.InvalidContentLength)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nContent-Length: 1, 1\r\n", Http1Error.InvalidContentLength)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nContent-Length: 0x1\r\n", Http1Error.InvalidContentLength)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nContent-Length:\r\n", Http1Error.InvalidContentLength)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nContent-Length: 99999999999999999999\r\n", Http1Error.InvalidContentLength)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nContent-Length: 1\r\nContent-Length: 1\r\n", Http1Error.DuplicateContentLength)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nContent-Length: 1\r\nTransfer-Encoding: chunked\r\n\r\n", Http1Error.ContentLengthWithTransferEncoding)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\nContent-Length: 1\r\n\r\n", Http1Error.ContentLengthWithTransferEncoding)]
    [InlineData("POST / HTTP/1.0\r\nTransfer-Encoding: chunked\r\n\r\n", Http1Error.TransferEncodingInHttp10)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\nTransfer-Encoding: chunked\r\n", Http1Error.DuplicateTransferEncoding)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: gzip, chunked\r\n", Http1Error.UnsupportedTransferEncoding)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: xchunked\r\n", Http1Error.UnsupportedTransferEncoding)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: \"chunked\"\r\n", Http1Error.UnsupportedTransferEncoding)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked;x\r\n", Http1Error.UnsupportedTransferEncoding)]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nExpect: 200-ok\r\n", Http1Error.UnsupportedExpectation)]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\nConnection: a b\r\n", Http1Error.InvalidConnectionHeader)]
    public void Refuses(string text, Http1Error error)
    {
        Assert.Equal(ParseStatus.Error, Parse(text));
        Assert.Equal(error, _parser.Error);
    }

    [Fact]
    public void Enforces_size_and_count_limits()
    {
        string many = string.Concat(Enumerable.Repeat("a: b\r\n", Http1Oracle.MaxHeaders));
        Assert.Equal(ParseStatus.Error, Parse("GET / HTTP/1.1\r\nHost: a\r\n" + many));
        Assert.Equal(Http1Error.TooManyHeaders, _parser.Error);
        Assert.Equal(ParseStatus.Error, Parse("GET /" + new string('a', 5000)));
        Assert.Equal(Http1Error.TargetTooLong, _parser.Error);
        Assert.Equal(ParseStatus.Error, Parse("GET / HTTP/1.1\r\nHost: a\r\nX: " + new string('a', 5000)));
        Assert.Equal(Http1Error.HeadTooLarge, _parser.Error);

        // Exactly at the limit is allowed, with body bytes behind it.
        string head = "GET / HTTP/1.1\r\nHost: a\r\nX: ";
        Assert.Equal(ParseStatus.Done, Parse(head + new string('a', Http1Oracle.MaxHead - head.Length - 4) + "\r\n\r\nbody"));
        Assert.Equal(Http1Oracle.MaxHead, _parser.Consumed);
    }

    [Fact]
    public void Slow_input_is_scanned_once()
    {
        // 32 KB fed byte by byte. Scanning again each time would read about 500 MB per round.
        byte[] input = Encoding.Latin1.GetBytes("GET / HTTP/1.1\r\nHost: a\r\nX: " + new string('a', 32_000));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        bool waited = true;
        for (int round = 0; round < 20; round++)
        {
            _parser.Reset();
            for (int i = 1; i <= input.Length; i++)
            {
                // An assertion here would cost more than the parser.
                waited &= _parser.Parse(input.AsSpan(0, i), Http1RequestParser.MaxHeadBytes) == ParseStatus.NeedMore;
            }
        }

        Assert.True(waited);
        Assert.True(clock.ElapsedMilliseconds < 1000, $"{clock.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Parsing_does_not_allocate()
    {
        byte[] input = "GET /a HTTP/1.1\r\nHost: example.com\r\nConnection: keep-alive\r\nCookie: a=b\r\nContent-Length: 0\r\n\r\n"u8.ToArray();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            _parser.Reset();
            _parser.Parse(input, 4096);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(Http1Error.None, _parser.Error);
    }
}

public class ChunkedDecoderTests
{
    private static ChunkStatus Decode(string text, out Http1Error error)
    {
        byte[] input = Encoding.Latin1.GetBytes(text);
        Http1Checks.Chunked(input, [.. Enumerable.Range(0, input.Length)]);
        Http1Checks.Chunked(input, []);
        var decoder = new ChunkedDecoder();
        int position = 0;
        ChunkStatus status;
        do
        {
            status = decoder.Read(input.AsSpan(position), out int consumed, out _);
            position += consumed;
        }
        while (status == ChunkStatus.Data);
        error = decoder.Error;
        return status;
    }

    [Theory]
    [InlineData("0\r\n\r\n")]
    [InlineData("5\r\nhello\r\n0\r\n\r\nnext")]
    [InlineData("000A;x=\"y z\"\r\n0123456789\r\n1\r\nx\r\n0;last\r\nTrailer: v\r\nB:\r\n\r\n")]
    public void Accepts(string text) => Assert.Equal(ChunkStatus.Done, Decode(text, out _));

    [Theory]
    [InlineData("\r\n", Http1Error.InvalidChunkSize)]
    [InlineData(" 5\r\n", Http1Error.InvalidChunkSize)]
    [InlineData("5 \r\n", Http1Error.InvalidChunkSize)]
    [InlineData("0x5\r\n", Http1Error.InvalidChunkSize)]
    [InlineData("-5\r\n", Http1Error.InvalidChunkSize)]
    [InlineData("5\n", Http1Error.InvalidChunkSize)]
    [InlineData("5\rx", Http1Error.InvalidChunkSize)]
    [InlineData("FFFFFFFFFFFFFFFF\r\n", Http1Error.InvalidChunkSize)]
    [InlineData("0000000000000005\r\n", Http1Error.InvalidChunkSize)]
    [InlineData("5;a\nhello", Http1Error.InvalidChunkExtension)]
    [InlineData("5;a\0", Http1Error.InvalidChunkExtension)]
    [InlineData("5;a\rb", Http1Error.InvalidChunkSize)]
    [InlineData("1\r\nab", Http1Error.InvalidChunkEnd)]
    [InlineData("1\r\na\n", Http1Error.InvalidChunkEnd)]
    [InlineData("1\r\na\r\r", Http1Error.InvalidChunkEnd)]
    [InlineData("0\r\n\n", Http1Error.InvalidTrailer)]
    [InlineData("0\r\na\r\n", Http1Error.InvalidTrailer)]
    [InlineData("0\r\na: b\n", Http1Error.InvalidTrailer)]
    [InlineData("0\r\na : b\r\n", Http1Error.InvalidTrailer)]
    [InlineData("0\r\n a: b\r\n", Http1Error.InvalidTrailer)]
    public void Refuses(string text, Http1Error expected)
    {
        Assert.Equal(ChunkStatus.Error, Decode(text, out Http1Error error));
        Assert.Equal(expected, error);
    }

    [Fact]
    public void Limits_cover_the_whole_body()
    {
        string chunk = "1;" + new string('e', 100) + "\r\nx\r\n";
        Assert.Equal(ChunkStatus.Error, Decode(string.Concat(Enumerable.Repeat(chunk, 50)), out Http1Error error));
        Assert.Equal(Http1Error.ChunkExtensionsTooLarge, error);
        Assert.Equal(ChunkStatus.Error, Decode("0\r\n" + string.Concat(Enumerable.Repeat("a: b\r\n", 2000)), out error));
        Assert.Equal(Http1Error.TrailersTooLarge, error);
    }
}

public class StatusLineTests
{
    [Fact]
    public void Every_code_fits()
    {
        Span<byte> buffer = stackalloc byte[StatusLine.MaxLength];
        for (int status = 100; status < 1000; status++)
        {
            int length = StatusLine.Write(buffer, status);
            Assert.StartsWith($"HTTP/1.1 {status} ", Encoding.ASCII.GetString(buffer[..length]), StringComparison.Ordinal);
        }

        Assert.Equal("HTTP/1.1 404 Not Found\r\n"u8, buffer[..StatusLine.Write(buffer, 404)]);
    }
}
