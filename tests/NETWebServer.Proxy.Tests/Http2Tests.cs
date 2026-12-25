using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using NETWebServer.Http.Features.Tests;
using NETWebServer.Http.Server.Tests;
using NETWebServer.Protocols.Http2;

namespace NETWebServer.Proxy.Tests;

/// <summary>Servers behind the proxy that speak HTTP/2.</summary>
public sealed class Http2Tests : ProxyTest
{
    private static TestServer Start(Http2Backend backend, string settings = "", string http = "") =>
        Start($"location / {{ proxy_pass http://app; proxy_http_version 2; {settings} }}", $"upstream app {{ server {backend.Address}; }} {http}");

    [Fact]
    public async Task Passes_requests_and_responses()
    {
        await using var backend = new Http2Backend(async c => await c.Reply($"{c.Header(":method")} {await c.ReadBodyAsync()}", "x-one: 1", "content-type: text/plain"));
        await using TestServer server = Start(backend);
        string response = await server.ExchangeAsync(Request("/a?b=c", "X-Two: 2\r\nCookie: k=v\r\nTE: trailers\r\nUpgrade: h2c\r\n"));
        Assert.Equal("200", Status(response));
        Assert.Contains("x-one: 1\r\n", response, StringComparison.Ordinal);
        Assert.Contains("Content-Type: text/plain\r\n", response, StringComparison.Ordinal);
        Assert.Equal("GET ", Chunks(Body(response)));
        Http2Call call = backend.Calls.Last();
        Assert.Equal([":method: GET", ":scheme: http", ":path: /a?b=c", ":authority: app"], call.Headers[..4]);
        Assert.Equal(("2", "k=v"), (call.Header("x-two"), call.Header("cookie")));
        Assert.DoesNotContain(call.Headers[4..], h => h.StartsWith(':') || h.StartsWith("te:", StringComparison.Ordinal) || h.StartsWith("host", StringComparison.Ordinal)
            || h.StartsWith("connection", StringComparison.Ordinal) || h.StartsWith("upgrade", StringComparison.Ordinal) || h.StartsWith("transfer", StringComparison.Ordinal));

        Assert.Equal("POST hello", Chunks(Body(await server.ExchangeAsync(Request("/", "Content-Length: 5\r\n", "POST", "hello")))));
        Assert.Equal("5", backend.Calls.Last().Header("content-length"));
        Assert.Equal("POST hello", Chunks(Body(await server.ExchangeAsync(Request("/", "Transfer-Encoding: chunked\r\n", "POST", "2\r\nhe\r\n3\r\nllo\r\n0\r\n\r\n")))));
        Assert.Equal(1, backend.Connections);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100_000)]
    [InlineData(1_000_000)]
    public async Task Passes_bodies_of_any_size(int size)
    {
        string body = new('x', size);
        await using var backend = new Http2Backend(async c =>
        {
            string received = await c.ReadBodyAsync();
            await c.Head([":status: 200", $"content-length: {received.Length}"]);
            for (int i = 0; i < received.Length; i += 1000)
            {
                await c.Data(received[i..Math.Min(i + 1000, received.Length)], end: i + 1000 >= received.Length);
            }
        });
        await using TestServer server = Start(backend);
        for (int i = 0; i < 3; i++)
        {
            // More than the window for responses, so the client must open it again and again.
            string response = await server.ExchangeAsync(Request("/", $"Content-Length: {size}\r\n", "PUT", body));
            Assert.Contains($"Content-Length: {size}\r\n", response, StringComparison.Ordinal);
            Assert.True(Body(response) == body, $"the body has changed: {i} {Body(response).Length} {server.ErrorLog}");
        }

        Assert.Equal(1, backend.Connections);
    }

    [Fact]
    public async Task Works_over_tls_and_demands_http2()
    {
        using var files = new Certificates();
        using X509Certificate2 authority = Certificates.Authority("Backend CA");
        using X509Certificate2 issued = Certificates.Issue(authority, "app");
        using X509Certificate2 certificate = Certificates.Usable(issued);
        string trusted = files.Root + "/ca.pem";
        await File.WriteAllTextAsync(trusted, authority.ExportCertificatePem(), TestContext.Current.CancellationToken);
        await using var backend = new Http2Backend(c => c.Reply(c.Header(":scheme")!), certificate);
        await using (TestServer server = Start($"location / {{ proxy_pass https://app; proxy_http_version 2; proxy_ssl_trusted_certificate \"{trusted}\"; }}", $"upstream app {{ server {backend.Address}; }}"))
        {
            Assert.Equal("https", Chunks(Body(await server.ExchangeAsync(Get))));
        }

        await using var old = new Backend(certificate: certificate);
        await using (TestServer server = Start($"location / {{ proxy_pass https://app; proxy_http_version 2; proxy_ssl_trusted_certificate \"{trusted}\"; }}", $"upstream app {{ server {old.Address}; }}"))
        {
            Assert.Equal("502", Status(await server.ExchangeAsync(Get)));
            Assert.Contains("HTTP/2", server.ErrorLog, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("HEAD", "200", "content-length: 7", "Content-Length: 7\r\n")]
    [InlineData("GET", "204", "x: y", "x: y\r\n")]
    [InlineData("GET", "304", "etag: \"a\"", "etag: \"a\"\r\n")]
    public async Task Responses_without_a_body(string method, string status, string header, string expected)
    {
        await using var backend = new Http2Backend(c => c.Head([$":status: {status}", header], end: true));
        await using TestServer server = Start(backend);
        for (int i = 0; i < 2; i++)
        {
            string response = await server.ExchangeAsync(Request("/", method: method));
            Assert.Equal(status, Status(response));
            Assert.Contains(expected, response, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("", Body(response));
        }

        Assert.Equal(1, backend.Connections);
    }

    [Fact]
    public async Task Skips_informational_responses()
    {
        await using var backend = new Http2Backend(async c =>
        {
            await c.Head([":status: 103", "link: </a.css>"]);
            await c.Head([":status: 100"]);
            await c.Reply("done");
        });
        await using TestServer server = Start(backend);
        Assert.Equal("done", Chunks(Body(await server.ExchangeAsync(Get))));
    }

    // Whatever is wrong with the answer, the client gets an error, never a mixture, and the connection is not used again.
    [Theory]
    [InlineData(":status: 200|X-Upper: 1")]
    [InlineData(":status: 200|:path: /")]
    [InlineData(":status: 2000")]
    [InlineData(":status: 101")]
    [InlineData("x: 1")]
    [InlineData(":status: 200|:status: 200")]
    [InlineData("x: 1|:status: 200")]
    [InlineData(":status: 200|connection: close")]
    [InlineData(":status: 200|transfer-encoding: chunked")]
    [InlineData(":status: 200|x: a\r\nInjected: 1")]
    [InlineData(":status: 200|content-length: 1|content-length: 2")]
    [InlineData(":status: 200|content-length: x")]
    [InlineData(":status: 200|bad name: 1")]
    public async Task Refuses_invalid_heads(string lines)
    {
        await using var backend = new Http2Backend(async c =>
        {
            // Raw names, because the encoder would repair them.
            byte[] block = [.. lines.Split('|').SelectMany(l =>
            {
                int colon = l.IndexOf(": ", 1, StringComparison.Ordinal);
                return (byte[])[0, (byte)colon, .. Encoding.Latin1.GetBytes(l[..colon]), (byte)(l.Length - colon - 2), .. Encoding.Latin1.GetBytes(l[(colon + 2)..])];
            })];
            await c.Connection.SendAsync(Http2FrameType.Headers, Http2Flags.EndHeaders, c.Stream, block);
            await c.Data("body", end: true);
        });
        await using TestServer server = Start(backend);
        string response = await server.ExchangeAsync(Get);
        Assert.Equal("502", Status(response));
        Assert.DoesNotContain("Injected", response, StringComparison.Ordinal);
        await TestServer.Eventually(() => backend.Open == 0, "the connection must end");
    }

    [Theory]
    [InlineData("content-length: 3", "toolong")]
    [InlineData("content-length: 30", "short")]
    public async Task A_wrong_length_never_looks_complete(string length, string body)
    {
        await using var backend = new Http2Backend(c => c.Reply(body, length));
        await using TestServer server = Start(backend);
        string response = await server.ExchangeAsync(Get);
        Assert.True(Status(response) == "502" || Body(response).Length < int.Parse(length[16..], CultureInfo.InvariantCulture), response);
        await TestServer.Eventually(() => backend.Open == 0, "the connection must end");
    }

    [Fact]
    public async Task An_unfinished_response_has_no_end()
    {
        await using var backend = new Http2Backend(async c =>
        {
            await c.Head([":status: 200"]);
            await c.Data("start");
            await c.Reset(Http2Error.Internal);
        });
        await using TestServer server = Start(backend);
        string response = await server.ExchangeAsync(Get);
        Assert.True(Status(response) == "502" || !response.EndsWith("0\r\n\r\n", StringComparison.Ordinal), response);
    }

    [Theory]
    [InlineData(Http2FrameType.Data, 1, 4)]
    [InlineData(Http2FrameType.Headers, 2, 1)]
    [InlineData(Http2FrameType.PushPromise, 1, 10)]
    [InlineData(Http2FrameType.Continuation, 1, 1)]
    [InlineData(Http2FrameType.Settings, 0, 5)]
    [InlineData(Http2FrameType.Ping, 0, 7)]
    [InlineData(Http2FrameType.WindowUpdate, 0, 4)]
    [InlineData(Http2FrameType.GoAway, 0, 2)]
    [InlineData(Http2FrameType.Data, 1, 20_000)]
    public async Task Ends_a_connection_that_breaks_the_rules(Http2FrameType type, int stream, int length)
    {
        await using var backend = new Http2Backend(c => c.Connection.SendAsync(type, Http2Flags.EndHeaders, stream, new byte[length]));
        await using TestServer server = Start(backend, "proxy_read_timeout 5s;");
        Assert.Equal("502", Status(await server.ExchangeAsync(Get)));
        await TestServer.Eventually(() => backend.Open == 0, "the connection must end");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Repeats_what_the_server_has_refused(bool goAway)
    {
        int calls = 0;
        await using var backend = new Http2Backend(async c =>
        {
            if (Interlocked.Increment(ref calls) != 2)
            {
                await c.Reply(await c.ReadBodyAsync());
            }
            else if (goAway)
            {
                await c.Connection.SendAsync(Http2FrameType.GoAway, 0, 0, [0, 0, 0, 1, 0, 0, 0, 0]);
            }
            else
            {
                await c.Reset(Http2Error.RefusedStream);
            }
        });
        await using TestServer server = Start(backend);
        string post = Request("/", "Content-Length: 2\r\n", "POST", "hi");
        Assert.Equal("hi", Chunks(Body(await server.ExchangeAsync(post))));

        // Even a POST may be sent again, because the server has not looked at it.
        Assert.Equal("hi", Chunks(Body(await server.ExchangeAsync(post))));
        Assert.Equal((3, 2), (calls, backend.Connections));
    }

    [Fact]
    public async Task Notices_a_goodbye_while_idle()
    {
        await using var backend = new Http2Backend(c => c.Reply("ok"));
        await using TestServer server = Start(backend);
        await server.ExchangeAsync(Get);
        await backend.GoAwayAsync(1);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal("ok", Chunks(Body(await server.ExchangeAsync(Get))));
        Assert.Equal(2, backend.Connections);
    }

    [Fact]
    public async Task Answers_pings_while_idle()
    {
        await using var backend = new Http2Backend(c => c.Reply("ok"));
        await using TestServer server = Start(backend);
        await server.ExchangeAsync(Get);
        Http2Backend.Connection connection = backend.Calls.Last().Connection;
        await connection.SendAsync(Http2FrameType.Ping, 0, 0, "12345678"u8.ToArray());
        await TestServer.Eventually(() => connection.Frames.Any(f => f.Type == Http2FrameType.Ping && f.Payload.AsSpan().SequenceEqual("12345678"u8)), "no answer to the ping");
        await server.ExchangeAsync(Get);
        Assert.Equal(1, backend.Connections);
    }

    [Fact]
    public async Task Respects_the_windows_of_the_server()
    {
        // Three bytes at a time, and none before the first update.
        await using var backend = new Http2Backend(async c =>
        {
            for (int i = 0; i < 4; i++)
            {
                await Task.Delay(20);
                await c.Connection.SendAsync(Http2FrameType.WindowUpdate, 0, c.Stream, [0, 0, 0, 3]);
            }

            await c.Reply(await c.ReadBodyAsync());
        })
        {
            Settings = [0, 4, 0, 0, 0, 0],
            OpensWindow = false,
        };
        await using TestServer server = Start(backend);
        await server.ExchangeAsync(Get);
        string response = await server.ExchangeAsync(Request("/", "Content-Length: 10\r\n", "POST", "0123456789"));
        Assert.Equal("0123456789", Chunks(Body(response)));
        Assert.All(backend.Calls.Last().Connection.Frames.Where(f => f.Type == Http2FrameType.Data), f => Assert.InRange(f.Payload.Length, 1, 3));
    }

    [Fact]
    public async Task An_early_answer_ends_the_upload()
    {
        await using var backend = new Http2Backend(async c =>
        {
            await c.Head([":status: 413", "content-length: 0"], end: true);
            await c.Reset(Http2Error.None);
        })
        { OpensWindow = false };
        await using TestServer server = Start(backend, "client_max_body_size 10m;");
        string response = await server.ExchangeAsync(Request("/", "Content-Length: 3000000\r\n", "POST", new string('x', 3_000_000)));
        Assert.Equal("413", Status(response));
        await TestServer.Eventually(() => backend.Open == 0, "a connection with an unfinished request must not be used again");
    }

    [Fact]
    public async Task The_timeouts_apply()
    {
        await using var backend = new Http2Backend(async c => await Task.Delay(c.Header(":path") == "/slow" ? 30_000 : 0, TestContext.Current.CancellationToken).ContinueWith(_ => { }, TaskScheduler.Default)) { OpensWindow = false };
        await using TestServer server = Start(backend, "proxy_read_timeout 300ms; proxy_send_timeout 300ms; client_max_body_size 10m;");
        Assert.Equal("504", Status(await server.ExchangeAsync(Get)));
        Assert.Equal("504", Status(await server.ExchangeAsync(Request("/", "Content-Length: 300000\r\n", "POST", new string('x', 300_000)))));
    }

    [Fact]
    public async Task Responses_can_be_cached()
    {
        await using var backend = new Http2Backend(c => c.Reply("cached", "cache-control: max-age=100"));
        await using TestServer server = Start(backend, "proxy_cache c;", "proxy_cache_path DIR/cache keys_zone=c:1m max_size=10m;".Replace("DIR", Path.Combine(Path.GetTempPath(), "nws-" + Guid.NewGuid().ToString("N")).Replace('\\', '/'), StringComparison.Ordinal));
        Assert.EndsWith("cached", (await server.ExchangeAsync(Get)).Replace("\r\n0\r\n\r\n", "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.EndsWith("cached", (await server.ExchangeAsync(Get)).Replace("\r\n0\r\n\r\n", "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Single(backend.Calls);
    }

    [Fact]
    public async Task Many_requests_at_once()
    {
        await using var backend = new Http2Backend(async c => await c.Reply(c.Header(":path") + await c.ReadBodyAsync()));
        await using TestServer server = Start(backend);
        await Parallel.ForAsync(0, 400, new ParallelOptions { MaxDegreeOfParallelism = 20, CancellationToken = TestContext.Current.CancellationToken }, async (i, _) =>
        {
            string body = new((char)('a' + i % 26), i * 50);
            string response = await server.ExchangeAsync(Request($"/{i}", $"Content-Length: {body.Length}\r\n", "POST", body));
            Assert.True(Status(response) == "200", response + server.ErrorLog);
            Assert.Equal($"/{i}{body}", Chunks(Body(response)));
        });
        Assert.InRange(backend.Connections, 1, 40);
    }

    // Random frames from a server that was taken over must cost no more than a failed request.
    [Fact]
    public async Task Random_answers_do_no_harm()
    {
        int seed = Environment.TickCount;
        TestContext.Current.TestOutputHelper!.WriteLine($"seed {seed}");
        var random = new Random(seed);
        await using var backend = new Http2Backend(async c =>
        {
            for (int i = random.Next(12); i >= 0; i--)
            {
                byte[] payload = new byte[random.Next(3) == 0 ? random.Next(500) : 4 * random.Next(4)];
                random.NextBytes(payload);
                switch (random.Next(8))
                {
                    case 0:
                        await c.Head([$":status: {random.Next(100, 600)}", "x: y"], random.Next(3) == 0);
                        break;
                    case 1:
                        await c.Head([":status: 200", $"content-length: {random.Next(50)}"]);
                        break;
                    case < 5:
                        await c.Data(new string('d', random.Next(100)), random.Next(4) == 0);
                        break;
                    case 5:
                        await c.Reset((Http2Error)random.Next(14));
                        break;
                    default:
                        await c.Connection.SendAsync((Http2FrameType)random.Next(12), (Http2Flags)random.Next(256), random.Next(2) * c.Stream, payload);
                        break;
                }
            }
        });
        await using TestServer server = Start(backend, "proxy_read_timeout 200ms;");
        await Parallel.ForAsync(0, 300, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = TestContext.Current.CancellationToken }, async (i, _) =>
        {
            // A response that breaks off is reset, so that it never looks complete.
            string response = await server.ExchangeAsync(i % 2 == 0 ? Get : Request("/", "Content-Length: 5\r\n", "POST", "hello"));
            Assert.True(response.StartsWith("HTTP/1.1 ", StringComparison.Ordinal) || response == "<reset>", response);
        });
        Assert.DoesNotContain("an error in the HTTP/2 client", server.ErrorLog, StringComparison.Ordinal);
    }
}
