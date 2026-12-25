using System.Text;

namespace NETWebServer.Protocols.Http1.Tests;

public class ResponseParserTests
{
    private readonly Http1ResponseParser _parser = new(20);

    private ParseStatus Parse(string text)
    {
        byte[] input = Encoding.Latin1.GetBytes(text);
        ParseStatus status = ParseStatus.NeedMore;

        // Byte by byte must give the same as all at once.
        for (int i = 0; i <= input.Length && status == ParseStatus.NeedMore; i++)
        {
            status = _parser.Parse(input.AsSpan(0, i), 4096);
        }

        var whole = new Http1ResponseParser(20);
        Assert.Equal(whole.Parse(input, 4096), status);
        Assert.Equal(whole.Error, _parser.Error);
        Assert.Equal(whole.Consumed, _parser.Consumed);
        Assert.Equal(whole.ContentLength, _parser.ContentLength);
        return status;
    }

    [Theory]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 5\r\n\r\n", ResponseBody.KnownLength, true)]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n", ResponseBody.None, true)]
    [InlineData("HTTP/1.1 200\r\nTransfer-Encoding: chunked\r\n\r\n", ResponseBody.Chunked, true)]
    [InlineData("HTTP/1.1 200 OK\r\n\r\n", ResponseBody.UntilClose, true)]
    [InlineData("HTTP/1.1 204 No\r\n\r\n", ResponseBody.None, true)]
    [InlineData("HTTP/1.1 304 Not Modified\r\nContent-Length: 7\r\n\r\n", ResponseBody.None, true)]
    [InlineData("HTTP/1.0 200 OK\r\nContent-Length: 5\r\n\r\n", ResponseBody.KnownLength, false)]
    [InlineData("HTTP/1.0 200 OK\r\nContent-Length: 5\r\nConnection: keep-alive\r\n\r\n", ResponseBody.KnownLength, true)]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: x, Close\r\n\r\n", ResponseBody.KnownLength, false)]
    public void Finds_the_end_of_the_body(string text, ResponseBody body, bool keepAlive)
    {
        Assert.Equal(ParseStatus.Done, Parse(text));
        Assert.Equal(body, _parser.BodyOf(toHead: false));
        Assert.Equal(ResponseBody.None, _parser.BodyOf(toHead: true));
        Assert.Equal(keepAlive, _parser.KeepAlive);
    }

    [Theory]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nTransfer-Encoding: chunked\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nContent-Length: 6\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 5, 6\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: +5\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 99999999999999999999\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nTransfer-Encoding: gzip, chunked\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nTransfer-Encoding: identity\r\n\r\n")]
    [InlineData("HTTP/1.0 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nA: b\r\n c\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nA : b\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nA: b\rc\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nA: b\0c\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nno colon\r\n\r\n")]
    [InlineData("HTTP/1.1 99 OK\r\n\r\n")]
    [InlineData("HTTP/1.1 2000 OK\r\n\r\n")]
    [InlineData("HTTP/1.1  200 OK\r\n\r\n")]
    [InlineData("HTTP/2.0 200 OK\r\n\r\n")]
    [InlineData("ICY 200 OK\r\n\r\n")]
    [InlineData("\r\nHTTP/1.1 200 OK\r\n\r\n")]
    [InlineData("<html>")]
    public void Refuses_what_could_be_read_in_two_ways(string text) => Assert.Equal(ParseStatus.Error, Parse(text));

    [Fact]
    public void Refuses_too_much()
    {
        Assert.Equal(ParseStatus.Error, Parse("HTTP/1.1 200 OK\r\n" + string.Concat(Enumerable.Repeat("A: b\r\n", 21)) + "\r\n"));
        Assert.Equal(ParseStatus.Error, new Http1ResponseParser(20).Parse(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nA: " + new string('x', 5000)), 4096));
    }

    [Fact]
    public void Knows_which_headers_belong_to_the_connection()
    {
        const string Text = "HTTP/1.1 200 OK\r\nConnection: X-Secret, close\r\nX-Secret: 1\r\n\r\n";
        Assert.Equal(ParseStatus.Done, Parse(Text));
        Assert.True(_parser.IsNamedByConnection(Encoding.ASCII.GetBytes(Text), "x-secret"u8));
        Assert.False(_parser.IsNamedByConnection(Encoding.ASCII.GetBytes(Text), "x-other"u8));
    }
}
