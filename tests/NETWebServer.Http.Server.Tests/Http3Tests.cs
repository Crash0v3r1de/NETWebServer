#pragma warning disable CA1416 // Skipped where QUIC does not exist.
using System.Net;
using System.Net.Quic;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using NETWebServer.Http.Features.Tests;
using NETWebServer.Net.Tls;
using NETWebServer.Protocols.Http3;
using static NETWebServer.Http.Server.Tests.Http3RawClient;

namespace NETWebServer.Http.Server.Tests;

public sealed class Http3Tests : IDisposable
{
    private readonly Certificates _files = new();
    private readonly X509Certificate2 _authority = Certificates.Authority("Test");
    private readonly string _tls;

    public Http3Tests()
    {
        Assert.SkipUnless(QuicListener.IsSupported, "This system has no QUIC.");
        using X509Certificate2 certificate = Certificates.Issue(_authority, "localhost");
        _tls = _files.Write("site", certificate);
    }

    public void Dispose()
    {
        _authority.Dispose();
        _files.Dispose();
    }

    private TestServer Server(string settings = "", string http = "", bool ssl = false) => new(_tls + settings, http, quic: true, ssl: ssl);

    private static HttpClient Browser(TestServer server, int connections = 1)
    {
        var handler = new SocketsHttpHandler { UseProxy = false, EnableMultipleHttp3Connections = connections > 1 };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        handler.SslOptions.TargetHost = "localhost";
        return new HttpClient(handler)
        {
            BaseAddress = new Uri($"https://{server.QuicListener!.Address}"),
            DefaultRequestVersion = HttpVersion.Version30,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Timeout = TimeSpan.FromSeconds(30),
        };
    }

    /// <summary>.NET 10 forgets some memory for each stream that was written to.</summary>
    [Fact]
    public async Task Closing_a_stream_frees_all_of_its_memory()
    {
        var protocol = new System.Net.Security.SslApplicationProtocol("test");
        using X509Certificate2 made = Certificates.Issue(_authority, "localhost");
        using X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
        await using QuicListener listener = await QuicListener.ListenAsync(new QuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ApplicationProtocols = [protocol],
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
            {
                DefaultStreamErrorCode = 0,
                DefaultCloseErrorCode = 0,
                ServerAuthenticationOptions = new() { ServerCertificate = certificate, ApplicationProtocols = [protocol] },
            }),
        }, TestContext.Current.CancellationToken);
        await using QuicConnection client = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            DefaultStreamErrorCode = 0,
            DefaultCloseErrorCode = 0,
            ClientAuthenticationOptions = new() { TargetHost = "localhost", ApplicationProtocols = [protocol], RemoteCertificateValidationCallback = (_, _, _, _) => true },
        }, TestContext.Current.CancellationToken);
        await using QuicConnection server = await listener.AcceptConnectionAsync(TestContext.Current.CancellationToken);
        QuicStream stream = await client.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, TestContext.Current.CancellationToken);
        await stream.WriteAsync("hello"u8.ToArray(), completeWrites: true, TestContext.Current.CancellationToken);
        await using (QuicStream other = await server.AcceptInboundStreamAsync(TestContext.Current.CancellationToken))
        {
            Assert.Equal(5, await other.ReadAtLeastAsync(new byte[10], 10, throwOnEndOfStream: false, TestContext.Current.CancellationToken));
        }

        // This tells us when a new version of .NET makes the workaround unnecessary.
        FieldInfo field = typeof(QuicStream).GetField("_sendBuffers", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True(field.FieldType.IsValueType, "QuicStreams.CloseAsync is not needed any more.");
        Assert.Equal(1, Count());
        await QuicStreams.CloseAsync(stream);
        Assert.Equal(0, Count());
        await QuicStreams.CloseAsync(stream);

        int Count() => (int)field.FieldType.GetProperty("Count")!.GetValue(field.GetValue(stream))!;
    }

    [Fact]
    public async Task Serves_a_common_client()
    {
        await using TestServer server = Server();
        using HttpClient client = Browser(server);
        for (int i = 0; i < 5; i++)
        {
            using HttpResponseMessage response = await client.GetAsync("/hello");
            Assert.Equal(HttpVersion.Version30, response.Version);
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
        await TestServer.Eventually(() => Regex.Count(server.AccessLog, "\n") == 9, server.AccessLog);
        Assert.Contains("GET /hello HTTP/3.0|200|13|5|.", server.AccessLog, StringComparison.Ordinal);
        Assert.Contains("GET /large HTTP/3.0|200|3000000|7|", server.AccessLog, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Answers_many_requests_at_once()
    {
        await using TestServer server = Server();
        using HttpClient client = Browser(server);

        // 150 MB in all. A small arm64 machine without instructions for AES needs 10 s for that, and longer beside other tests.
        client.Timeout = TimeSpan.FromMinutes(3);
        byte[] large = new byte[200_000];
        new Random(1).NextBytes(large);
        await Task.WhenAll(Enumerable.Range(0, 200).Select(async i =>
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
        }));
    }

    [Fact]
    public async Task Clients_over_TCP_learn_about_it()
    {
        await using var server = new TestServer(_tls + "listen 127.0.0.1:45678 quic;", ssl: true);
        using HttpClient client = new(new SocketsHttpHandler { UseProxy = false, SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true } });
        using HttpResponseMessage response = await client.GetAsync($"https://{server.Listener!.Address}/hello");

        // The client leaves out "ma=86400", which is also the default.
        Assert.Equal("h3=\":45678\"", response.Headers.GetValues("Alt-Svc").Single());

        await using var quiet = new TestServer(_tls + "listen 127.0.0.1:45678 quic; http3_advertise off;", ssl: true);
        using HttpResponseMessage other = await client.GetAsync($"https://{quiet.Listener!.Address}/hello");
        Assert.False(other.Headers.Contains("Alt-Svc"));
    }

    [Fact]
    public async Task Bodies_in_pieces_with_unknown_frames_and_trailers()
    {
        await using TestServer server = Server();
        await using Http3RawClient client = await ConnectAsync(server);
        (string head, string body) = await client.ExchangeAsync(
            [.. Frame(0x21, 1, 2, 3), .. Request("/echo", "POST", "content-length: 4"), .. Frame(0, (byte)'a', (byte)'b'), .. Frame(0x40, new byte[9000]), .. Frame(0), .. Frame(0, (byte)'c', (byte)'d'), .. Headers("x-end: 1"), .. Frame(0x21)]);
        Assert.StartsWith(":status: 200\n", head, StringComparison.Ordinal);
        Assert.Equal("abcd", body);
    }

    [Fact]
    public async Task A_request_can_come_byte_by_byte()
    {
        await using TestServer server = Server();
        await using Http3RawClient client = await ConnectAsync(server);
        byte[] request = [.. Request("/echo", "POST"), .. Frame(0, "hello"u8.ToArray())];
        await using QuicStream stream = await client.OpenAsync(request[..1], end: false);
        for (int i = 1; i < request.Length; i++)
        {
            await stream.WriteAsync(request.AsMemory(i, 1), i == request.Length - 1);
        }

        Assert.Equal("hello", (await ReadAsync(stream)).Body);
    }

    [Fact]
    public async Task Joins_cookies_and_makes_a_host_header()
    {
        await using TestServer server = Server("location = /h { return 200 \"$http_cookie|$http_host|$host|$http3|$http2|$server_protocol|$scheme|$ssl_protocol|$ssl_server_name\"; }");
        await using Http3RawClient client = await ConnectAsync(server);
        Assert.Equal("a=1; b=2; c=3|localhost|localhost|h3||HTTP/3.0|https|TLSv1.3|localhost", (await client.ExchangeAsync(Request("/h", "GET", "cookie: a=1", "x: y", "cookie: b=2", "cookie: c=3"))).Body);
    }

    [Fact]
    public async Task HEAD_has_a_length_and_no_body()
    {
        await using TestServer server = Server();
        await using Http3RawClient client = await ConnectAsync(server);
        (string head, string body) = await client.ExchangeAsync(Request("/hello", "HEAD"));
        Assert.Contains("content-length: 13\n", head, StringComparison.Ordinal);
        Assert.Equal("", body);
    }

    [Fact]
    public async Task Too_large_headers_get_431()
    {
        await using TestServer server = Server(http: "large_client_header_buffers 2 1k; max_headers 20;");
        await using Http3RawClient client = await ConnectAsync(server);
        Assert.StartsWith(":status: 431\n", (await client.ExchangeAsync(Request("/hello", "GET", "x: " + new string('a', 2100)))).Head, StringComparison.Ordinal);
        Assert.StartsWith(":status: 431\n", (await client.ExchangeAsync(Request("/hello", "GET", [.. Enumerable.Range(0, 30).Select(i => $"x: {i}")]))).Head, StringComparison.Ordinal);
        Assert.StartsWith(":status: 200\n", (await client.ExchangeAsync(Request("/hello"))).Head, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Asks_for_a_body_that_waits()
    {
        await using TestServer server = Server();
        await using Http3RawClient client = await ConnectAsync(server);
        await using QuicStream stream = await client.OpenAsync(Request("/echo", "POST", "expect: 100-continue"), end: false);
        byte[] first = new byte[100];
        int count = await stream.ReadAsync(first);
        Assert.Equal(Convert.ToHexString(Frame(1, 0, 0, 0xFF, 0)), Convert.ToHexString(first[..count]));
        await stream.WriteAsync(Frame(0, "late"u8.ToArray()), true);
        Assert.Equal("late", (await ReadAsync(stream)).Body);
    }

    [Fact]
    public async Task An_unfinished_response_is_reset()
    {
        await using TestServer server = Server();
        await using Http3RawClient client = await ConnectAsync(server);
        foreach (string path in (string[])["/short", "/throw-late"])
        {
            await using QuicStream stream = await client.OpenAsync(Request(path));
            Assert.Equal(Http3Error.Internal, await ReadResetAsync(stream));
        }

        Assert.Equal("Hello, World!", (await client.ExchangeAsync(Request("/hello"))).Body);
    }

    [Fact]
    public async Task A_body_that_nobody_reads_does_no_harm()
    {
        await using TestServer server = Server();
        using HttpClient client = Browser(server);
        for (int i = 0; i < 10; i++)
        {
            using HttpResponseMessage response = await client.PostAsync("/hello", new ByteArrayContent(new byte[500_000]));
            Assert.Equal("Hello, World!", await response.Content.ReadAsStringAsync());
        }
    }

    public static TheoryData<string, string> BrokenRequests => new()
    {
        { "no path", ":method: GET|:scheme: https|:authority: a" },
        { "no method", ":scheme: https|:authority: a|:path: /" },
        { "no scheme", ":method: GET|:authority: a|:path: /" },
        { "no host", ":method: GET|:scheme: https|:path: /" },
        { "two paths", ":method: GET|:scheme: https|:authority: a|:path: /|:path: /b" },
        { "pseudo header late", ":method: GET|:scheme: https|:authority: a|x: y|:path: /" },
        { "unknown pseudo header", ":method: GET|:scheme: https|:authority: a|:path: /|:x: y" },
        { "other host", ":method: GET|:scheme: https|:authority: a|:path: /|host: b" },
        { "connection", ":method: GET|:scheme: https|:authority: a|:path: /|connection: close" },
        { "transfer-encoding", ":method: POST|:scheme: https|:authority: a|:path: /|transfer-encoding: chunked" },
        { "te", ":method: GET|:scheme: https|:authority: a|:path: /|te: gzip" },
        { "line break in a value", ":method: GET|:scheme: https|:authority: a|:path: /|x: a\r\nb: c" },
        { "line break in the path", ":method: GET|:scheme: https|:authority: a|:path: /\r\n" },
        { "a body that is missing", ":method: POST|:scheme: https|:authority: a|:path: /echo|content-length: 5" },
        { "two lengths", ":method: POST|:scheme: https|:authority: a|:path: /echo|content-length: 5|content-length: 5" },
    };

    [Theory]
    [MemberData(nameof(BrokenRequests))]
    public async Task Broken_requests_end_only_their_stream(string what, string lines)
    {
        await using TestServer server = Server();
        await using Http3RawClient client = await ConnectAsync(server);
        await using QuicStream stream = await client.OpenAsync(Headers(lines.Split('|')));
        Assert.True(await ReadResetAsync(stream) == Http3Error.Message, what);
        Assert.Equal("Hello, World!", (await client.ExchangeAsync(Request("/hello"))).Body);
        await TestServer.Eventually(() => server.AccessLog.Contains("/hello", StringComparison.Ordinal), "log");
        Assert.Equal(1, Regex.Count(server.AccessLog, "\n"));
    }

    [Fact]
    public async Task Bodies_with_a_wrong_length_end_only_their_stream()
    {
        await using TestServer server = Server();
        await using Http3RawClient client = await ConnectAsync(server);
        foreach (byte[] body in (byte[][])[Frame(0, 1, 2, 3), Frame(0, 1), [.. Frame(0, 1, 2), .. Headers(":path: /")]])
        {
            await using QuicStream stream = await client.OpenAsync([.. Request("/echo", "POST", "content-length: 2"), .. body]);
            Assert.Equal(Http3Error.Message, await ReadResetAsync(stream));
        }

        await using QuicStream empty = await client.OpenAsync([]);
        Assert.Equal(Http3Error.RequestIncomplete, await ReadResetAsync(empty));
        Assert.Equal("Hello, World!", (await client.ExchangeAsync(Request("/hello"))).Body);
    }

    // The rules of RFC 9114 and RFC 9204 whose violation ends the connection. A stream starts with
    // its kind in "u" for one direction, and "r" is a stream for a request.
    [Theory]
    [InlineData("r", "0003616161", Http3Error.FrameUnexpected)] // DATA first
    [InlineData("r", "0400", Http3Error.FrameUnexpected)] // SETTINGS
    [InlineData("r", "0200", Http3Error.FrameUnexpected)] // PRIORITY of HTTP/2
    [InlineData("r", "0600", Http3Error.FrameUnexpected)] // PING of HTTP/2
    [InlineData("r", "0700", Http3Error.FrameUnexpected)] // GOAWAY
    [InlineData("r", "0500", Http3Error.FrameUnexpected)] // PUSH_PROMISE
    [InlineData("r", "0105 0000", Http3Error.Frame)] // cut off
    [InlineData("r", "01", Http3Error.Frame)]
    [InlineData("r", "0100", Http3Error.QpackDecompression)]
    [InlineData("r", "0103 000080", Http3Error.QpackDecompression)] // the table
    [InlineData("u", "00", Http3Error.StreamCreation)] // a second control stream
    [InlineData("u", "0100", Http3Error.StreamCreation)] // a push
    [InlineData("u", "023f01", Http3Error.QpackEncoderStream)]
    [InlineData("u", "0380", Http3Error.QpackDecoderStream)]
    [InlineData("u", "02", Http3Error.ClosedCriticalStream)]
    [InlineData("c", "0400 0400", Http3Error.FrameUnexpected)]
    [InlineData("c", "0400 000161", Http3Error.FrameUnexpected)]
    [InlineData("c", "0400 0100", Http3Error.FrameUnexpected)]
    [InlineData("c", "0400 0800", Http3Error.FrameUnexpected)]
    [InlineData("c", "0400 030100", Http3Error.Id)]
    [InlineData("c", "0400 0700", Http3Error.Frame)]
    [InlineData("c", "0400 0d020000", Http3Error.Frame)]
    [InlineData("c", "0d0100", Http3Error.MissingSettings)]
    [InlineData("c", "2100", Http3Error.MissingSettings)]
    [InlineData("c", "0402 0200", Http3Error.Settings)]
    [InlineData("c", "0404 06010601", Http3Error.Settings)]
    [InlineData("c", "0480010000", Http3Error.ExcessiveLoad)]
    public async Task Other_faults_end_the_connection(string kind, string hex, Http3Error error)
    {
        await using TestServer server = Server();
        await using Http3RawClient client = await ConnectAsync(server, kind == "c" ? hex : "0400");
        if (kind != "c")
        {
            // The server reads both control streams at the same time. If this one ended, that could be noticed first.
            _ = await client.OpenAsync(Hex(hex), end: hex != "00", kind == "u" ? QuicStreamType.Unidirectional : QuicStreamType.Bidirectional);
        }

        Assert.Equal(error, await client.ReadCloseAsync());
        await TestServer.Eventually(() => server.ErrorLog.Contains("broke the rules of HTTP/3", StringComparison.Ordinal), server.ErrorLog);
    }

    [Fact]
    public async Task What_may_be_ignored_is_ignored()
    {
        await using TestServer server = Server();

        // Settings with an unknown one, MAX_PUSH_ID, GOAWAY, a priority, and a frame of an unknown kind.
        await using Http3RawClient client = await ConnectAsync(server, "0405 0640ff2105 0d0103 070100 800f070004 00753d31 2102ffff");
        _ = await client.OpenAsync(Hex("0220"), end: false, QuicStreamType.Unidirectional);
        _ = await client.OpenAsync(Hex("0344"), end: false, QuicStreamType.Unidirectional);
        _ = await client.OpenAsync(Hex("21ffff"), end: false, QuicStreamType.Unidirectional);
        _ = await client.OpenAsync([], end: true, QuicStreamType.Unidirectional);
        Assert.Equal("Hello, World!", (await client.ExchangeAsync(Request("/hello"))).Body);
        await Task.Delay(100);
        Assert.Equal("Hello, World!", (await client.ExchangeAsync(Request("/hello"))).Body);
    }

    [Fact]
    public async Task Rapid_reset_is_stopped()
    {
        await using TestServer server = Server();
        await using Http3RawClient client = await ConnectAsync(server);
        try
        {
            for (int i = 0; i < 2000; i++)
            {
                QuicStream stream = await client.OpenAsync(Request("/slow"));
                stream.Abort(QuicAbortDirection.Both, 0x10C);
                await stream.DisposeAsync();
            }

            Assert.Fail("The connection still lives.");
        }
        catch (QuicException)
        {
            Assert.Equal(Http3Error.ExcessiveLoad, await client.ReadCloseAsync());
        }

        await TestServer.Eventually(() => server.Connections.Count == 0, "closed");
        Assert.True(server.SlowRequests < 500, $"{server.SlowRequests} requests ran");
    }

    [Fact]
    public async Task Frames_without_a_purpose_are_stopped()
    {
        await using TestServer server = Server();
        await using Http3RawClient client = await ConnectAsync(server);
        await using QuicStream stream = await client.OpenAsync(Request("/count", "POST"), end: false);
        byte[] nothing = [.. Enumerable.Repeat(Frame(0), 1000).SelectMany(f => f)];
        await Assert.ThrowsAsync<QuicException>(async () =>
        {
            for (int i = 0; i < 1000; i++)
            {
                await stream.WriteAsync(nothing);
            }
        });
        Assert.Equal(Http3Error.ExcessiveLoad, await client.ReadCloseAsync());
    }

    [Fact]
    public async Task Slow_clients_run_into_the_time_limits()
    {
        await using TestServer server = Server("client_header_timeout 300ms; keepalive_timeout 300ms; client_body_timeout 300ms; send_timeout 500ms;");
        await using (Http3RawClient headers = await ConnectAsync(server))
        {
            await using QuicStream slow = await headers.OpenAsync(Request("/hello")[..5], end: false);
            Assert.Equal(Http3Error.RequestIncomplete, await ReadResetAsync(slow));
            await using QuicStream body = await headers.OpenAsync(Request("/echo", "POST"), end: false);
            Assert.StartsWith(":status: 408\n", (await ReadAsync(body)).Head, StringComparison.Ordinal);
            Assert.Equal(Http3Error.None, await headers.ReadCloseAsync());
        }

        await using (Http3RawClient silent = await ConnectAsync(server))
        {
            Assert.Equal(Http3Error.None, await silent.ReadCloseAsync());
        }

        // It asks for much and reads nothing.
        await using Http3RawClient lazy = await ConnectAsync(server);
        await using QuicStream large = await lazy.OpenAsync(Request("/large"));
        await TestServer.Eventually(() => server.AccessLog.Contains("/large", StringComparison.Ordinal), "the response never ended");
        Assert.DoesNotContain("/large HTTP/3.0|200|3000000", server.AccessLog, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Closing_waits_for_requests_in_progress()
    {
        await using TestServer server = Server();
        await using Http3RawClient client = await ConnectAsync(server);
        await using QuicStream slow = await client.OpenAsync(Request("/slow"));
        await TestServer.Eventually(() => server.SlowRequests == 1, "started");
        QuicStream control = await client.Connection.AcceptInboundStreamAsync();
        server.QuicEndpoint!.Close();
        server.Connections.SettingsChanged();
        Assert.Equal("Hello, World!", (await client.ExchangeAsync(Request("/hello"))).Body);
        Assert.Equal("slow", (await ReadAsync(slow)).Body);
        byte[] frames = new byte[100];
        int length = 0;
        try
        {
            int count;
            while ((count = await control.ReadAsync(frames.AsMemory(length))) > 0)
            {
                length += count;
            }
        }
        catch (QuicException)
        {
            // The connection ends without ending this stream.
        }

        // The first GOAWAY names no request, and the second one the first that was not accepted.
        Assert.EndsWith("0708FFFFFFFFFFFFFFFC070108", Convert.ToHexString(frames[..length]), StringComparison.Ordinal);
        Assert.Equal(Http3Error.None, await client.ReadCloseAsync());
    }

    [Fact]
    public async Task Busy_clients_lose_no_request_when_their_connection_is_replaced()
    {
        await using TestServer server = Server(http: "keepalive_requests 40;");
        using HttpClient client = Browser(server);
        await Parallel.ForEachAsync(Enumerable.Range(0, 500), new ParallelOptions { MaxDegreeOfParallelism = 10 }, async (i, stop) =>
        {
            if (i % 50 == 0)
            {
                // Now and then all are quiet, which is what the server waits for.
                await Task.Delay(200, stop);
            }

            while (true)
            {
                try
                {
                    using HttpResponseMessage response = await client.PostAsync("/echo", new ByteArrayContent(new byte[i]), stop);
                    Assert.Equal(i, (await response.Content.ReadAsByteArrayAsync(stop)).Length);
                    return;
                }
                catch (HttpRequestException e) when (e.InnerException is QuicException { QuicError: QuicError.OperationAborted })
                {
                    // HttpClient closes a connection that it was told to leave, and now and then another of
                    // its requests has just begun on it. The server has rejected and closed nothing then.
                }
            }
        });
    }

    [Fact]
    public async Task A_connection_with_enough_requests_ends_only_in_a_quiet_moment()
    {
        await using TestServer server = Server(http: "keepalive_requests 3;");
        await using Http3RawClient client = await ConnectAsync(server);
        await using QuicStream control = await client.Connection.AcceptInboundStreamAsync();
        byte[] frames = new byte[100];
        int length = await control.ReadAsync(frames);
        for (int i = 0; i < 20; i++)
        {
            Assert.Equal("Hello, World!", (await client.ExchangeAsync(Request("/hello"))).Body);
        }

        // It is told once it starts no more, even if a response is still on its way.
        Task<int> next = control.ReadAsync(frames.AsMemory(length)).AsTask();
        await using QuicStream open = await client.OpenAsync(Request("/slow"), end: false);
        Assert.False(next.IsCompleted, "The client was told to leave while it was busy.");
        length += await next.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.EndsWith("0708FFFFFFFFFFFFFFFC", Convert.ToHexString(frames[..length]), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Clients_may_disappear_at_any_moment()
    {
        await using TestServer server = Server();
        for (int i = 0; i < 20; i++)
        {
            await using Http3RawClient client = await ConnectAsync(server);
            _ = await client.OpenAsync(Request("/large"));
            _ = await client.OpenAsync(Request("/slow"));
            _ = await client.OpenAsync(Request("/echo", "POST"), end: false);
            await Task.Delay(i);
        }

        await TestServer.Eventually(() => server.Connections.Count == 0, "closed");
        await TestServer.Eventually(() => server.Buffers.Rented == 0, "buffers");
    }

    [Fact]
    public async Task Clients_prove_who_they_are()
    {
        File.WriteAllText(_files.Root + "/ca.pem", _authority.ExportCertificatePem());
        await using TestServer server = Server($"ssl_verify_client optional; ssl_client_certificate {_files.Root}/ca.pem; location = /who {{ return 200 \"$ssl_client_verify $ssl_client_s_dn\"; }}");
        await using Http3RawClient nobody = await ConnectAsync(server);
        Assert.Equal("NONE ", (await nobody.ExchangeAsync(Request("/who"))).Body);

        using X509Certificate2 issued = Certificates.Issue(_authority, "alice", client: true);
        using X509Certificate2 known = Certificates.Usable(issued);
        await using Http3RawClient alice = await ConnectAsync(server, certificate: known);
        string answer = (await alice.ExchangeAsync(Request("/who"))).Body;
        Assert.True(answer == "SUCCESS CN=alice", answer + server.ErrorLog);

        using X509Certificate2 otherAuthority = Certificates.Authority("Other");
        using X509Certificate2 forged = Certificates.Issue(otherAuthority, "alice", client: true);
        using X509Certificate2 stranger = Certificates.Usable(forged);
        await using Http3RawClient mallory = await ConnectAsync(server, certificate: stranger);
        Assert.StartsWith(":status: 400\n", (await mallory.ExchangeAsync(Request("/who"))).Head, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Random_frames_do_no_harm()
    {
        await using TestServer server = Server();
        var random = new Random(7);
        for (int i = 0; i < 30; i++)
        {
            await using Http3RawClient client = await ConnectAsync(server);
            try
            {
                for (int j = 0; j < 20; j++)
                {
                    byte[] bytes = [.. random.Next(2) == 0 ? Request("/echo", "POST") : [], .. new byte[random.Next(200)]];
                    random.NextBytes(bytes.AsSpan(random.Next(bytes.Length + 1)));
                    _ = await client.OpenAsync(bytes, random.Next(2) == 0, random.Next(3) == 0 ? QuicStreamType.Unidirectional : QuicStreamType.Bidirectional).WaitAsync(TimeSpan.FromSeconds(1));
                }
            }
            catch (Exception e) when (e is QuicException or TimeoutException)
            {
                // Expected: most of it breaks a rule.
            }
        }

        await using Http3RawClient good = await ConnectAsync(server);
        Assert.Equal("Hello, World!", (await good.ExchangeAsync(Request("/hello"))).Body);
    }
}
