using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using NETWebServer.Http.Features.Tests;
using NETWebServer.Protocols.Http2;
using static NETWebServer.Http.Server.Tests.Http2RawClient;

namespace NETWebServer.Http.Server.Tests;

public class Http2Tests
{
    private static TestServer Server(string settings = "", string http = "", bool ssl = false) => new(settings, "http2 on; " + http, ssl: ssl);

    private static HttpClient Browser(TestServer server) => new(new SocketsHttpHandler { UseProxy = false })
    {
        BaseAddress = new Uri($"http://{server.Listener!.Address}"),
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        Timeout = TimeSpan.FromSeconds(30),
    };

    [Fact]
    public async Task Serves_a_common_client()
    {
        await using TestServer server = Server();
        using HttpClient client = Browser(server);
        for (int i = 0; i < 5; i++)
        {
            using HttpResponseMessage response = await client.GetAsync("/hello");
            Assert.Equal(HttpVersion.Version20, response.Version);
            Assert.Equal("Hello, World!", await response.Content.ReadAsStringAsync());
            Assert.Equal(13, response.Content.Headers.ContentLength);
            Assert.Equal("NETWebServer", response.Headers.Server.ToString());
            Assert.NotNull(response.Headers.Date);
        }

        Assert.Equal("one" + "two" + new string('x', 10_000), await client.GetStringAsync("/stream"));
        Assert.Equal(3_000_000, (await client.GetByteArrayAsync("/large")).Length);
        using HttpResponseMessage headers = await client.GetAsync("/bigheader");
        Assert.Equal(20, headers.Headers.GetValues("X-Large").Count());
        using HttpResponseMessage missing = await client.GetAsync("/missing");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        await TestServer.Eventually(() => server.AccessLog.Contains("GET /hello HTTP/2.0|200|13|5|.", StringComparison.Ordinal), server.AccessLog);
        Assert.Contains("GET /large HTTP/2.0|200|3000000|7|", server.AccessLog, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Answers_many_requests_at_once()
    {
        await using TestServer server = Server();
        using HttpClient client = Browser(server);
        byte[] large = new byte[400_000];
        new Random(1).NextBytes(large);
        IEnumerable<Task> requests = Enumerable.Range(0, 400).Select(async i =>
        {
            if (i % 4 == 0)
            {
                byte[] sent = large[..(i * 1000 + 1)];
                using HttpResponseMessage response = await client.PostAsync("/echo", new ByteArrayContent(sent));
                Assert.Equal(sent, await response.Content.ReadAsByteArrayAsync());
            }
            else if (i % 4 == 1)
            {
                Assert.Equal(3_000_000, (await client.GetByteArrayAsync("/large")).Length);
            }
            else
            {
                Assert.Equal("Hello, World!", await client.GetStringAsync("/hello"));
            }
        });
        await Task.WhenAll(requests);
    }

    [Fact]
    public async Task Works_over_TLS_and_only_when_turned_on()
    {
        using var files = new Certificates();
        using X509Certificate2 authority = Certificates.Authority("Test");
        using X509Certificate2 certificate = Certificates.Issue(authority, "localhost");
        string tls = files.Write("site", certificate);
        await using TestServer server = Server(tls, ssl: true);
        await using TestServer old = new(tls, ssl: true);
        using var handler = new SocketsHttpHandler { UseProxy = false };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        using var client = new HttpClient(handler) { DefaultRequestVersion = HttpVersion.Version20, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower };
        foreach ((TestServer target, Version version) in ((TestServer, Version)[])[(server, HttpVersion.Version20), (old, HttpVersion.Version11)])
        {
            using HttpResponseMessage response = await client.GetAsync($"https://{target.Listener!.Address}/hello");
            Assert.Equal(version, response.Version);
            Assert.Equal("Hello, World!", await response.Content.ReadAsStringAsync());
        }

        Assert.Equal(3_000_000, (await client.GetByteArrayAsync($"https://{server.Listener!.Address}/large")).Length);
    }

    [Fact]
    public async Task HTTP_1_still_works_on_the_same_port()
    {
        await using TestServer server = Server();
        Assert.Contains("Hello, World!", await server.ExchangeAsync("GET /hello HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n"), StringComparison.Ordinal);
        Assert.Contains("HTTP/1.1 404", await server.ExchangeAsync("PRINT / HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n"), StringComparison.Ordinal);
        await using var plain = new TestServer();
        Assert.StartsWith("HTTP/1.1 505", await plain.ExchangeAsync("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Understands_a_preface_that_comes_byte_by_byte()
    {
        await using TestServer server = Server();
        using Http2RawClient client = await ConnectAsync(server, settings: null);
        foreach (byte b in (byte[])[.. Http2Defaults.Preface, .. Frame(Http2FrameType.Settings, 0, 0, []), .. Request(1, "/hello")])
        {
            await client.SendAsync([b]);
        }

        Assert.Equal("Hello, World!", (await client.ReadResponseAsync(1)).Body);
    }

    [Fact]
    public async Task Joins_cookies_and_makes_a_host_header()
    {
        await using TestServer server = Server("location = /values { return 200 \"$http_cookie|$http_host|$host|$server_protocol|$request|$http_x_a\"; }");
        using Http2RawClient client = await ConnectAsync(server);
        await client.SendAsync(Request(1, "/values?q=1", "GET", true, "cookie: a=1", "x-a: b", "cookie: c=2", "cookie: d=3"));
        Assert.Equal("a=1; c=2; d=3|a|a|HTTP/2.0|GET /values?q=1 HTTP/2.0|b", (await client.ReadResponseAsync(1)).Body);
    }

    [Fact]
    public async Task HEAD_has_a_length_and_no_body()
    {
        await using TestServer server = Server();
        using Http2RawClient client = await ConnectAsync(server);
        await client.SendAsync(Request(1, "/hello", "HEAD"));
        (string head, string body) = await client.ReadResponseAsync(1);
        Assert.Contains("content-length: 13\n", head, StringComparison.Ordinal);
        Assert.Equal("", body);
        await client.SendAsync(Request(3, "/stream", "HEAD"));
        Assert.Equal("", (await client.ReadResponseAsync(3)).Body);
    }

    [Fact]
    public async Task Bodies_may_have_padding_and_trailers()
    {
        await using TestServer server = Server();
        using Http2RawClient client = await ConnectAsync(server);
        await client.SendAsync(Request(1, "/echo", "POST", end: false));
        await client.SendAsync(Http2FrameType.Data, Http2Flags.Padded, 1, "03 6162 000000");
        await client.SendAsync(Http2FrameType.Data, 0, 1, "63");
        await client.SendAsync(Http2FrameType.Headers, Http2Flags.EndHeaders | Http2Flags.EndStream, 1, Block("x-sum: 1"));
        Assert.Equal("abc", (await client.ReadResponseAsync(1)).Body);
    }

    [Fact]
    public async Task Header_blocks_may_come_in_pieces()
    {
        await using TestServer server = Server();
        using Http2RawClient client = await ConnectAsync(server);
        byte[] block = Block(":method: GET", ":scheme: http", ":path: /hello", ":authority: a", "x-long: " + new string('v', 20_000));
        await client.SendAsync(Http2FrameType.Headers, Http2Flags.EndStream, 1, block[..100]);
        await client.SendAsync(Http2FrameType.Continuation, 0, 1, block[100..16_000]);
        await client.SendAsync(Http2FrameType.Continuation, Http2Flags.EndHeaders, 1, block[16_000..]);
        Assert.Equal("Hello, World!", (await client.ReadResponseAsync(1)).Body);
    }

    [Fact]
    public async Task Too_large_headers_get_431()
    {
        await using TestServer server = Server(http: "large_client_header_buffers 4 8k; max_headers 10;");
        using Http2RawClient client = await ConnectAsync(server);
        await client.SendAsync(Request(1, "/hello", "GET", true, [.. Enumerable.Range(0, 11).Select(i => $"x-{i}: v")]));
        Assert.StartsWith(":status: 431\n", (await client.ReadResponseAsync(1)).Head, StringComparison.Ordinal);
        await client.SendAsync(Request(3, "/hello"));
        Assert.Equal("Hello, World!", (await client.ReadResponseAsync(3)).Body);
    }

    [Fact]
    public async Task Asks_for_a_body_that_waits()
    {
        await using TestServer server = Server();
        using Http2RawClient client = await ConnectAsync(server);
        await client.SendAsync(Request(1, "/echo", "POST", false, "expect: 100-continue"));
        Frame first = await client.ReadAsync(Http2FrameType.Headers);
        Assert.False(first.Header.Has(Http2Flags.EndStream));
        await client.SendAsync(Http2FrameType.Data, Http2Flags.EndStream, 1, "61");
        Assert.Equal("a", (await client.ReadResponseAsync(1)).Body);
    }

    [Fact]
    public async Task Sends_no_more_than_the_client_allows()
    {
        await using TestServer server = Server();
        using Http2RawClient client = await ConnectAsync(server, "0004 00000005");
        await client.SendAsync(Request(1, "/hello"));
        Assert.Equal("Hello", Encoding.ASCII.GetString((await client.ReadAsync(Http2FrameType.Data)).Payload));

        // A smaller window makes the remaining one negative.
        await client.SendAsync(Http2FrameType.Settings, 0, 0, "0004 00000002");
        await client.SendAsync(Http2FrameType.WindowUpdate, 0, 1, "00000003");
        await client.SendAsync(Http2FrameType.Ping, 0, 0, "0000000000000000");
        _ = await client.ReadAsync(Http2FrameType.Ping);
        await client.SendAsync(Http2FrameType.WindowUpdate, 0, 1, "00000004");
        Assert.Equal(", W", (await client.ReadAsync(Http2FrameType.Data)).Payload.Aggregate("", (t, b) => t + (char)b)[..3]);
    }

    [Fact]
    public async Task An_unfinished_response_is_reset()
    {
        await using TestServer server = Server();
        using Http2RawClient client = await ConnectAsync(server);
        await client.SendAsync(Request(1, "/throw-late"));
        Assert.Equal("<ResetStream Internal>", (await client.ReadResponseAsync(1)).Body);
        await client.SendAsync(Request(3, "/short"));
        Assert.Equal("<ResetStream Internal>", (await client.ReadResponseAsync(3)).Body);
        await client.SendAsync(Request(5, "/throw"));
        Assert.StartsWith(":status: 503\n", (await client.ReadResponseAsync(5)).Head, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_body_that_nobody_reads_does_not_stop_the_connection()
    {
        await using TestServer server = Server();
        using Http2RawClient client = await ConnectAsync(server);
        for (int stream = 1; stream < 80; stream += 2)
        {
            await client.SendAsync(Request(stream, "/hello", "POST", end: false));
            await client.SendAsync(Http2FrameType.Data, 0, stream, new byte[16_000]);
            Assert.Equal("Hello, World!", (await client.ReadResponseAsync(stream)).Body);
            Frame reset = await client.ReadAsync(Http2FrameType.ResetStream);
            Assert.Equal((stream, Http2Error.None), (reset.Header.StreamId, reset.Error));

            // Sent before the client knew. It must not be an error.
            await client.SendAsync(Http2FrameType.Data, Http2Flags.EndStream, stream, new byte[16_000]);
        }
    }

    // The client gets no answer, only the reset of this stream, and can go on.
    [Theory]
    [InlineData(":method: GET|:scheme: http|:path: /")]                                              // No host
    [InlineData(":method: GET|:scheme: http|:authority: a")]
    [InlineData(":method: GET|:path: /|:authority: a")]
    [InlineData(":scheme: http|:path: /|:authority: a")]
    [InlineData(":method: GET|:method: GET|:scheme: http|:path: /|:authority: a")]
    [InlineData(":method: GET|:scheme: http|:path: /|:path: /|:authority: a")]
    [InlineData(":method: GET|:scheme: http|:path: |:authority: a")]
    [InlineData(":method: GET|:scheme: http|:path: hello|:authority: a")]
    [InlineData(":method: GET|:scheme: http|:path: *|:authority: a")]
    [InlineData(":method: GET|:scheme: http|:path: /a b|:authority: a")]
    [InlineData(":method: GET|:scheme: ftp|:path: /|:authority: a")]
    [InlineData(":method: G T|:scheme: http|:path: /|:authority: a")]
    [InlineData(":method: GET|:scheme: http|:path: /|:authority: a@b")]
    [InlineData(":method: GET|:scheme: http|:path: /|:authority: a|host: b")]
    [InlineData(":method: GET|:scheme: http|:path: /|host: a|host: a")]
    [InlineData(":method: GET|:scheme: http|:path: /|host: a|:authority: a")]                       // A pseudo header at the end
    [InlineData(":method: GET|:scheme: http|:path: /|:authority: a|:status: 200")]
    [InlineData(":method: GET|:scheme: http|:path: /|:authority: a|:protocol: websocket")]
    [InlineData(":method: GET|:scheme: http|:path: /|:authority: a|X-Upper: 1")]
    [InlineData(":method: GET|:scheme: http|:path: /|:authority: a|x a: 1")]
    [InlineData(":method: GET|:scheme: http|:path: /|:authority: a|x: 1\r\nevil: 2")]
    [InlineData(":method: GET|:scheme: http|:path: /|:authority: a|x:  1")]
    [InlineData(":method: GET|:scheme: http|:path: /|:authority: a|connection: close")]
    [InlineData(":method: GET|:scheme: http|:path: /|:authority: a|transfer-encoding: chunked")]
    [InlineData(":method: GET|:scheme: http|:path: /|:authority: a|upgrade: websocket")]
    [InlineData(":method: GET|:scheme: http|:path: /|:authority: a|keep-alive: 5")]
    [InlineData(":method: GET|:scheme: http|:path: /|:authority: a|proxy-connection: close")]
    [InlineData(":method: GET|:scheme: http|:path: /|:authority: a|te: gzip")]
    [InlineData(":method: GET|:scheme: http|:path: /|:authority: a|content-length: 5")]             // There is no body
    [InlineData(":method: GET|:scheme: http|:path: /|:authority: a|content-length: +0")]
    [InlineData(":method: GET|:scheme: http|:path: /|:authority: a|content-length: 0|content-length: 0")]
    [InlineData(":method: CONNECT|:scheme: http|:path: /|:authority: a:1")]
    public async Task Refuses_malformed_requests(string lines)
    {
        await using TestServer server = Server();
        using Http2RawClient client = await ConnectAsync(server);
        await client.SendAsync(Http2FrameType.Headers, Http2Flags.EndHeaders | Http2Flags.EndStream, 1, Block(lines.Split('|')));
        Assert.Equal(("", "<ResetStream Protocol>"), await client.ReadResponseAsync(1));
        await client.SendAsync(Request(3, "/hello"));
        Assert.Equal("Hello, World!", (await client.ReadResponseAsync(3)).Body);
        await TestServer.Eventually(() => server.ErrorLog.Contains("sent an invalid request", StringComparison.Ordinal), server.ErrorLog);
        Assert.DoesNotContain("evil", server.ErrorLog, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("content-length: 2", "616263")]
    [InlineData("content-length: 4", "616263")]
    public async Task The_body_must_have_the_length_it_claims(string length, string body)
    {
        await using TestServer server = Server();
        using Http2RawClient client = await ConnectAsync(server);
        await client.SendAsync(Request(1, "/echo", "POST", false, length));
        await client.SendAsync(Http2FrameType.Data, Http2Flags.EndStream, 1, body);
        Assert.Equal(("", "<ResetStream Protocol>"), await client.ReadResponseAsync(1));
    }

    // Each is a frame after the first SETTINGS frame: type, flags, stream, payload.
    [Theory]
    [InlineData(0, 0, 0, "00", Http2Error.Protocol)]                 // DATA without a stream
    [InlineData(0, 0, 1, "00", Http2Error.Protocol)]                 // For a stream that was never opened
    [InlineData(0, 8, 1, "", Http2Error.FrameSize)]                  // Padded, without the length of the padding
    [InlineData(1, 5, 0, "82", Http2Error.Protocol)]                 // HEADERS without a stream
    [InlineData(1, 5, 2, "82", Http2Error.Protocol)]                 // An even number
    [InlineData(1, 5, 1, "80", Http2Error.Compression)]
    [InlineData(1, 13, 1, "05 82", Http2Error.Protocol)]             // More padding than frame
    [InlineData(1, 37, 1, "0000", Http2Error.FrameSize)]             // A priority that is cut off
    [InlineData(1, 37, 1, "00000001 00 82", Http2Error.Protocol)]    // It depends on itself
    [InlineData(2, 0, 1, "00000001 00", Http2Error.Protocol)]
    [InlineData(2, 0, 1, "00000003", Http2Error.FrameSize)]
    [InlineData(3, 0, 1, "00000000", Http2Error.Protocol)]           // RST_STREAM for an idle stream
    [InlineData(3, 0, 0, "00000000", Http2Error.Protocol)]
    [InlineData(4, 0, 1, "", Http2Error.Protocol)]                   // SETTINGS for a stream
    [InlineData(4, 0, 0, "0004", Http2Error.FrameSize)]
    [InlineData(4, 1, 0, "0004 00000005", Http2Error.FrameSize)]
    [InlineData(4, 0, 0, "0002 00000002", Http2Error.Protocol)]
    [InlineData(4, 0, 0, "0004 80000000", Http2Error.FlowControl)]
    [InlineData(4, 0, 0, "0005 00003fff", Http2Error.Protocol)]
    [InlineData(5, 4, 1, "00000002 82", Http2Error.Protocol)]        // PUSH_PROMISE
    [InlineData(6, 0, 0, "00", Http2Error.FrameSize)]
    [InlineData(6, 0, 1, "0000000000000000", Http2Error.Protocol)]
    [InlineData(7, 0, 1, "0000000000000000", Http2Error.Protocol)]
    [InlineData(8, 0, 0, "00000000", Http2Error.Protocol)]
    [InlineData(8, 0, 0, "7fffffff", Http2Error.FlowControl)]
    [InlineData(8, 0, 1, "00000001", Http2Error.Protocol)]           // WINDOW_UPDATE for an idle stream
    [InlineData(8, 0, 0, "0001", Http2Error.FrameSize)]
    [InlineData(9, 4, 1, "82", Http2Error.Protocol)]                 // CONTINUATION without HEADERS
    public async Task Ends_the_connection_after_a_fault(int type, int flags, int stream, string payload, Http2Error expected)
    {
        await using TestServer server = Server();
        using Http2RawClient client = await ConnectAsync(server);
        await client.SendAsync((Http2FrameType)type, (Http2Flags)flags, stream, payload);
        Assert.Equal(expected, await client.ReadGoAwayAsync());
        await TestServer.Eventually(() => server.ErrorLog.Contains("broke the rules of HTTP/2", StringComparison.Ordinal), server.ErrorLog);
    }

    [Fact]
    public async Task Other_faults_that_end_the_connection()
    {
        await using TestServer server = Server();
        async Task Expect(Http2Error error, params byte[][] frames)
        {
            using Http2RawClient client = await ConnectAsync(server);
            await client.SendAsync([.. frames.SelectMany(f => f)]);
            Assert.Equal(error, await client.ReadGoAwayAsync());
        }

        // A header block that is interrupted, by another stream or another type.
        byte[] open = Frame(Http2FrameType.Headers, 0, 1, Block(":method: GET"));
        await Expect(Http2Error.Protocol, open, Frame(Http2FrameType.Continuation, Http2Flags.EndHeaders, 3, []));
        await Expect(Http2Error.Protocol, open, Frame(Http2FrameType.Ping, 0, 0, new byte[8]));
        await Expect(Http2Error.EnhanceYourCalm, [open, .. Enumerable.Repeat(Frame(Http2FrameType.Continuation, 0, 1, []), 17)]);
        await Expect(Http2Error.EnhanceYourCalm, [open, .. Enumerable.Repeat(Frame(Http2FrameType.Continuation, 0, 1, new byte[16_000]), 3)]);

        // A stream number below the last one, and a frame that is too large.
        await Expect(Http2Error.StreamClosed, Request(5, "/hello"), Request(3, "/hello"));
        await Expect(Http2Error.FrameSize, [0, 0x40, 1, 0, 0, 0, 0, 0, 1]);

        using Http2RawClient noSettings = await ConnectAsync(server, settings: null);
        await noSettings.SendAsync([.. Http2Defaults.Preface, .. Request(1, "/hello")]);
        Assert.Equal(Http2Error.Protocol, await noSettings.ReadGoAwayAsync());
    }

    [Fact]
    public async Task Data_beyond_the_window_is_refused()
    {
        await using TestServer server = Server();
        using Http2RawClient client = await ConnectAsync(server);
        await client.SendAsync(Request(1, "/slow", "POST", end: false));
        for (int i = 0; i < 5; i++)
        {
            await client.SendAsync(Http2FrameType.Data, 0, 1, new byte[16_000]);
        }

        Assert.Equal("<ResetStream FlowControl>", (await client.ReadResponseAsync(1)).Body);
    }

    [Fact]
    public async Task Streams_above_the_limit_are_refused()
    {
        await using TestServer server = Server("http2_max_concurrent_streams 2;");
        using Http2RawClient client = await ConnectAsync(server);
        await client.SendAsync([.. Request(1, "/slow"), .. Request(3, "/slow"), .. Request(5, "/hello")]);
        Assert.Equal((5, Http2Error.RefusedStream), await client.ReadAsync(Http2FrameType.ResetStream) is { } reset ? (reset.Header.StreamId, reset.Error) : default);
    }

    // CVE-2023-44487: streams that are reset at once must still count until their work has stopped.
    [Fact]
    public async Task Rapid_reset_is_stopped()
    {
        await using TestServer server = Server("http2_max_concurrent_streams 10;");
        using Http2RawClient client = await ConnectAsync(server);
        byte[] cancel = [0, 0, 0, (byte)Http2Error.Cancel];
        byte[] attack = [.. Enumerable.Range(0, 5000).SelectMany(i => (byte[])[.. Request(2 * i + 1, "/slow"), .. Frame(Http2FrameType.ResetStream, 0, 2 * i + 1, cancel)])];
        await SendDespiteEndAsync(client, attack);
        await TestServer.Eventually(() => server.ErrorLog.Contains("EnhanceYourCalm", StringComparison.Ordinal), server.ErrorLog);
        client.Dispose();
        await TestServer.Eventually(() => server.Connections.Count == 0, "the connection must end");
        Assert.InRange(server.SlowRequests, 0, 10);
        Assert.InRange(Regex.Count(server.AccessLog, "/slow"), 1, 250); // 100 at once, and some more with time
        Assert.Contains("GET /slow HTTP/2.0|499|0|", server.AccessLog, StringComparison.Ordinal);
    }

    // CVE-2025-8671: the client makes the server reset the streams.
    [Fact]
    public async Task Provoked_resets_are_stopped()
    {
        await using TestServer server = Server("http2_max_concurrent_streams 10;");
        using Http2RawClient client = await ConnectAsync(server);
        byte[] attack = [.. Enumerable.Range(0, 5000).SelectMany(i => (byte[])[.. Request(2 * i + 1, "/slow"), .. Frame(Http2FrameType.WindowUpdate, 0, 2 * i + 1, new byte[4])])];
        await SendDespiteEndAsync(client, attack);
        await TestServer.Eventually(() => server.ErrorLog.Contains("EnhanceYourCalm", StringComparison.Ordinal), server.ErrorLog);
        client.Dispose();
        await TestServer.Eventually(() => server.Connections.Count == 0, "the connection must end");
        Assert.InRange(server.SlowRequests, 0, 10);
        Assert.InRange(Regex.Count(server.AccessLog, "/slow"), 1, 250); // 100 at once, and some more with time
    }

    [Theory]
    [InlineData(Http2FrameType.Ping, 0, 8)]
    [InlineData(Http2FrameType.Settings, 0, 0)]
    [InlineData(Http2FrameType.Priority, 1, 5)]
    [InlineData((Http2FrameType)99, 1, 0)]
    public async Task Floods_of_cheap_frames_are_stopped(Http2FrameType type, int stream, int size)
    {
        await using TestServer server = Server();
        using Http2RawClient client = await ConnectAsync(server);
        byte[] frame = Frame(type, 0, stream, new byte[size]);
        await SendDespiteEndAsync(client, [.. Enumerable.Repeat(frame, 20_000).SelectMany(f => f)]);
        await TestServer.Eventually(() => server.ErrorLog.Contains("EnhanceYourCalm", StringComparison.Ordinal), server.ErrorLog);
        client.Dispose();
        await TestServer.Eventually(() => server.Connections.Count == 0, "the connection must end");
    }

    [Fact]
    public async Task A_client_that_takes_nothing_is_dropped()
    {
        await using TestServer server = Server("send_timeout 300ms;");
        using Http2RawClient client = await ConnectAsync(server, "0004 00000000");
        await client.SendAsync([.. Request(1, "/large"), .. Request(3, "/large")]);
        Assert.Equal(Http2Error.Cancel, (await client.ReadAsync(Http2FrameType.ResetStream)).Error);
        Assert.Equal(Http2Error.Cancel, (await client.ReadAsync(Http2FrameType.ResetStream)).Error);
        await TestServer.Eventually(() => Regex.Count(server.AccessLog, @"/large HTTP/2.0\|200\|0\|") == 2, server.AccessLog);
    }

    [Fact]
    public async Task Slow_clients_run_into_the_time_limits()
    {
        await using TestServer server = Server("client_header_timeout 300ms; keepalive_timeout 300ms; client_body_timeout 300ms;");
        using Http2RawClient headers = await ConnectAsync(server);
        await headers.SendAsync(Http2FrameType.Headers, 0, 1, Block(":method: GET"));
        Assert.Equal(Http2Error.EnhanceYourCalm, await headers.ReadGoAwayAsync());

        using Http2RawClient body = await ConnectAsync(server);
        await body.SendAsync(Request(1, "/echo", "POST", end: false));
        Assert.StartsWith(":status: 408\n", (await body.ReadResponseAsync(1)).Head, StringComparison.Ordinal);
        Assert.Equal(Http2Error.None, await body.ReadGoAwayAsync());

        using Http2RawClient silent = await ConnectAsync(server);
        Assert.Equal(Http2Error.None, await silent.ReadGoAwayAsync());
    }

    [Fact]
    public async Task Closing_waits_for_requests_in_progress()
    {
        await using TestServer server = Server();
        using Http2RawClient client = await ConnectAsync(server);
        await client.SendAsync(Request(1, "/slow"));
        await TestServer.Eventually(() => server.Connections.CollectSettingsInUse().Count == 1, "in use");
        _ = await client.ReadAsync(Http2FrameType.Settings);
        await Task.Delay(100);
        server.Endpoint.Close();
        server.Connections.SettingsChanged();
        Assert.Equal(Http2Error.None, (await client.ReadAsync(Http2FrameType.GoAway)).Error);
        await client.SendAsync(Request(3, "/hello"));

        // The client sent this one before it could know, so it is answered as well.
        Assert.Equal("Hello, World!", Encoding.ASCII.GetString((await client.ReadAsync(Http2FrameType.Data)).Payload));
        Assert.Equal("slow", Encoding.ASCII.GetString((await client.ReadAsync(Http2FrameType.Data)).Payload));
        Assert.Equal(Http2Error.None, (await client.ReadAsync(Http2FrameType.GoAway)).Error);
        Assert.Null(await client.ReadAsync());
    }

    [Fact]
    public async Task The_last_request_is_named_after_the_client_knows()
    {
        await using TestServer server = Server(http: "keepalive_requests 1;");
        using Http2RawClient client = await ConnectAsync(server);
        await client.SendAsync(Request(1, "/echo", "POST", end: false));
        Assert.Equal("7FFFFFFF00000000", Convert.ToHexString((await client.ReadAsync(Http2FrameType.GoAway)).Payload));
        Frame ping = await client.ReadAsync(Http2FrameType.Ping);

        // On its way before the client read that.
        await client.SendAsync(Request(3, "/echo", "POST", end: false));
        await client.SendAsync(Http2FrameType.Ping, Http2Flags.Ack, 0, ping.Payload);
        Assert.Equal("0000000300000000", Convert.ToHexString((await client.ReadAsync(Http2FrameType.GoAway)).Payload));

        // Too late, but no reason to end the others.
        await client.SendAsync(Request(5, "/echo", "POST", end: false));
        await client.SendAsync(Http2FrameType.WindowUpdate, 0, 5, "00000100");
        await client.SendAsync(Http2FrameType.Data, Http2Flags.EndStream, 5, "6262");
        await client.SendAsync(Http2FrameType.Data, Http2Flags.EndStream, 1, "61");
        Assert.Equal("a", (await client.ReadResponseAsync(1)).Body);
        await client.SendAsync(Http2FrameType.Data, Http2Flags.EndStream, 3, "63");
        Assert.Equal("c", (await client.ReadResponseAsync(3)).Body);
        Assert.Null(await client.ReadAsync());
    }

    [Fact]
    public async Task A_connection_with_enough_requests_ends_only_in_a_quiet_moment()
    {
        await using TestServer server = Server(http: "keepalive_requests 3;");
        using HttpClient client = Browser(server);
        for (int i = 0; i < 30; i++)
        {
            Assert.Equal("Hello, World!", await client.GetStringAsync("/hello"));
            await Task.Delay(5);
        }

        Assert.Equal(1, server.Connections.Count);
        await TestServer.Eventually(() => server.Connections.Count == 0, "ended");
    }

    [Fact]
    public async Task The_client_closes_first_if_it_does_so_in_time()
    {
        await using TestServer server = Server(http: "keepalive_requests 1;");
        using Http2RawClient client = await ConnectAsync(server);
        await client.SendAsync(Request(1, "/hello"));
        _ = await client.ReadAsync(Http2FrameType.GoAway);
        _ = await client.ReadAsync(Http2FrameType.GoAway);
        Task<Frame?> next = client.ReadAsync();
        await Task.Delay(1500);
        Assert.False(next.IsCompleted, "The server closed the connection at once.");
        Assert.Null(await next.WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public async Task Slow_readers_get_everything_when_their_connection_ends()
    {
        using var files = new Certificates();
        using X509Certificate2 authority = Certificates.Authority("Test");
        using X509Certificate2 certificate = Certificates.Issue(authority, "localhost");
        string tls = files.Write("site", certificate);
        await using TestServer server = Server(tls, "keepalive_requests 1;", ssl: true);
        await Parallel.ForEachAsync(Enumerable.Range(0, 60), new ParallelOptions { MaxDegreeOfParallelism = 10 }, async (i, stop) =>
        {
            using var handler = new SocketsHttpHandler { UseProxy = false, InitialHttp2StreamWindowSize = 1 << 20 };
            handler.SslOptions.RemoteCertificateValidationCallback = delegate { return true; };
            handler.SslOptions.EnabledSslProtocols = i % 2 == 0 || !NETWebServer.Platform.SystemInfo.HasTls13 ? System.Security.Authentication.SslProtocols.Tls12 : System.Security.Authentication.SslProtocols.Tls13;
            using var client = new HttpClient(handler) { DefaultRequestVersion = HttpVersion.Version20, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact };
            using HttpResponseMessage response = await client.GetAsync($"https://{server.Listener!.Address}/large", HttpCompletionOption.ResponseHeadersRead, stop);
            await using Stream body = await response.Content.ReadAsStreamAsync(stop);
            byte[] buffer = new byte[100_000];
            int length = 0;
            int count;
            while ((count = await body.ReadAsync(buffer, stop)) > 0)
            {
                length += count;
                await Task.Delay(i % 5 * 4, stop);
            }

            Assert.Equal(3_000_000, length);
        });
    }

    [Fact]
    public async Task A_client_that_does_not_confirm_is_not_waited_for()
    {
        await using TestServer server = Server(http: "keepalive_requests 1;");
        using Http2RawClient client = await ConnectAsync(server);
        await client.SendAsync(Request(1, "/hello"));
        _ = await client.ReadAsync(Http2FrameType.Headers);
        Assert.Equal(Http2Error.None, await client.ReadGoAwayAsync());
    }

    [Fact]
    public async Task Busy_clients_lose_no_request_when_their_connection_is_replaced()
    {
        await using TestServer server = Server(http: "keepalive_requests 40;");
        using HttpClient client = Browser(server);
        await Parallel.ForEachAsync(Enumerable.Range(0, 1000), new ParallelOptions { MaxDegreeOfParallelism = 20 }, async (i, stop) =>
        {
            using HttpResponseMessage response = await client.PostAsync("/echo", new ByteArrayContent(new byte[i]), stop);
            Assert.Equal(i, (await response.Content.ReadAsByteArrayAsync(stop)).Length);
        });
    }

    [Fact]
    public async Task Urgent_responses_come_first()
    {
        await using TestServer server = Server();
        using Http2RawClient client = await ConnectAsync(server);
        await client.SendAsync([.. Request(1, "/large", "GET", true, "priority: u=5"), .. Request(3, "/large", "GET", true, "priority: u=1, i")]);

        // Both have used up the window of the connection by now.
        int received = 0;
        while (received < 65535)
        {
            received += (await client.ReadAsync(Http2FrameType.Data)).Payload.Length;
        }

        await client.SendAsync(Http2FrameType.WindowUpdate, 0, 1, "00100000");
        await client.SendAsync(Http2FrameType.WindowUpdate, 0, 3, "00100000");
        await Task.Delay(100);
        await client.SendAsync(Http2FrameType.WindowUpdate, 0, 0, "00010000");
        for (received = 0; received < 65536;)
        {
            Frame data = await client.ReadAsync(Http2FrameType.Data);
            Assert.Equal(3, data.Header.StreamId);
            received += data.Payload.Length;
        }
    }

    [Fact]
    public async Task Clients_may_disappear_at_any_moment()
    {
        await using TestServer server = Server();
        for (int i = 0; i < 60; i++)
        {
            using Http2RawClient client = await ConnectAsync(server);
            await client.SendAsync([.. Request(1, "/large"), .. Request(3, "/slow"), .. Request(5, "/echo", "POST", end: false), .. Frame(Http2FrameType.Data, 0, 5, new byte[i * 100])]);
            await Task.Delay(i % 6);
        }

        await TestServer.Eventually(() => server.Connections.Count == 0, "all connections must end");
        await TestServer.Eventually(() => Regex.Count(server.AccessLog, "/large") <= 60, server.AccessLog);
    }

    // Whatever comes, the server must survive, end the connection and give all memory back. The end
    // of the test server checks the rest.
    [Fact]
    public async Task Random_frames_do_no_harm()
    {
        int seed = Environment.TickCount;
        TestContext.Current.TestOutputHelper!.WriteLine($"seed {seed}");
        var random = new Random(seed);
        await using TestServer server = Server("client_body_timeout 1s; client_header_timeout 1s; keepalive_timeout 1s; send_timeout 1s;");
        await Parallel.ForAsync(0, 300, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = TestContext.Current.CancellationToken }, async (_, _) =>
        {
            byte[] bytes;
            lock (random)
            {
                bytes = [.. Enumerable.Range(0, random.Next(1, 60)).SelectMany(_ => RandomFrame(random))];
            }

            using Http2RawClient client = await ConnectAsync(server);
            await SendDespiteEndAsync(client, bytes);
        });

        await TestServer.Eventually(() => server.Connections.Count == 0, "every connection must end");
        using HttpClient browser = Browser(server);
        Assert.Equal("Hello, World!", await browser.GetStringAsync("/hello"));
    }

    private static byte[] RandomFrame(Random random)
    {
        string[] paths = ["/hello", "/echo", "/large", "/stream", "/slow", "/missing", "*", ""];
        int stream = random.Next(12);
        byte[] payload = new byte[random.Next(4) == 0 ? random.Next(300) : 4 * random.Next(4)];
        random.NextBytes(payload);
        byte[] frame = random.Next(10) switch
        {
            < 4 => Request(2 * stream + 1, paths[random.Next(paths.Length)], random.Next(2) == 0 ? "GET" : "POST", random.Next(2) == 0),
            < 6 => Frame(Http2FrameType.Data, (Http2Flags)random.Next(2), 2 * stream + 1, payload),
            6 => Frame(Http2FrameType.WindowUpdate, 0, stream, [0, 0, (byte)random.Next(256), 1]),
            7 => Frame(Http2FrameType.ResetStream, 0, 2 * stream + 1, new byte[4]),
            8 => Frame((Http2FrameType)random.Next(12), (Http2Flags)random.Next(256), stream, payload),
            _ => Frame(Http2FrameType.Settings, 0, 0, [0, (byte)random.Next(8), 0, 0, (byte)random.Next(256), (byte)random.Next(256)]),
        };
        if (random.Next(20) == 0)
        {
            frame[random.Next(frame.Length)] ^= (byte)(1 << random.Next(8));
        }

        return frame;
    }

    private static async Task SendDespiteEndAsync(Http2RawClient client, byte[] bytes)
    {
        Task<Http2Error?> end = client.ReadGoAwayAsync();
        try
        {
            await client.SendAsync(bytes);
        }
        catch (IOException)
        {
            // The server has closed the connection, as it should.
        }

        _ = await end;
    }
}
