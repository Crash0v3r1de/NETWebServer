using System.Diagnostics;
using NETWebServer.Core;
using NETWebServer.Http.Server.Tests;

namespace NETWebServer.Proxy.Tests;

/// <summary>What the client gets to see, whatever the other server sends.</summary>
public sealed class ResponseTests : ProxyTest
{
    [Theory]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nContent-Length: 6\r\n\r\nhello!")]
    [InlineData("HTTP/1.1 200 OK\r\nX: a\rSet-Cookie: evil=1\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nX: a\0b\r\n\r\n")]
    [InlineData("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: upgrade\r\n\r\n")]
    [InlineData("HTTP/1.1 abc\r\n\r\n")]
    [InlineData("not http at all")]
    [InlineData("HTTP/1.1 200 OK\r\nX-Unfinished: 1\r\n")]
    [InlineData("")]
    public async Task Hides_broken_responses(string raw)
    {
        await LocalTraffic.RequireUnalteredAsync();
        await using var backend = new Backend(c => c.Raw(raw));
        await using TestServer server = Start(backend);
        string response = await server.ExchangeAsync(Get);
        Assert.Equal("502", Status(response));
        Assert.DoesNotContain("evil", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refuses_endless_heads()
    {
        await using var backend = new Backend(async c =>
        {
            await c.Send("HTTP/1.1 200 OK\r\n");
            for (int i = 0; i < 100_000; i++)
            {
                await c.Send($"X-{i}: {new string('x', 1000)}\r\n");
            }
        });
        await using TestServer server = Start(backend);
        Assert.Equal("502", Status(await server.ExchangeAsync(Get)));

        await using var interim = new Backend(async c =>
        {
            for (int i = 0; i < 100_000; i++)
            {
                await c.Send("HTTP/1.1 103 Early Hints\r\nLink: x\r\n\r\n");
            }
        });
        await using TestServer second = Start(interim);
        Assert.Equal("502", Status(await second.ExchangeAsync(Get)));
    }

    [Theory]
    [InlineData("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n1;x=y\r\n!\r\n0\r\nX-T: 1\r\n\r\n", "hello!")]
    [InlineData("HTTP/1.1 103 Early Hints\r\nLink: x\r\n\r\nHTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok", "ok")]
    [InlineData("HTTP/1.0 200 OK\r\n\r\nuntil the end", "until the end")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n", "")]
    [InlineData("HTTP/1.1 299 Odd\r\nContent-Length: 1\r\n\r\nx", "x")]
    public async Task Passes_every_kind_of_body_on(string raw, string expected)
    {
        await using var backend = new Backend(c => c.Raw(raw));
        await using TestServer server = Start(backend);
        string response = await server.ExchangeAsync(Get);
        Assert.StartsWith("HTTP/1.1 2", response, StringComparison.Ordinal);
        Assert.DoesNotContain("X-T", response, StringComparison.Ordinal);
        Assert.Equal(expected, response.Contains("chunked", StringComparison.Ordinal) ? Chunks(Body(response)) : Body(response));
    }

    [Theory]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\nshort")]
    [InlineData("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\nzz\r\n")]
    public async Task An_unfinished_response_does_not_look_complete(string raw)
    {
        await using var backend = new Backend(c => c.Raw(raw));
        await using TestServer server = Start(backend, http: "log_format l \"$status $upstream_status\";");
        string response = await server.ExchangeAsync(Get);
        Assert.False(response.EndsWith("0\r\n\r\n", StringComparison.Ordinal), response);
        Assert.False(response.Contains("Content-Length: 5\r\n", StringComparison.Ordinal), response);
        await TestServer.Eventually(() => server.ErrorLog.Contains("[error]", StringComparison.Ordinal), server.ErrorLog);
    }

    [Theory]
    [InlineData("HEAD", "HTTP/1.1 200 OK\r\nContent-Length: 1234\r\n\r\n", "Content-Length: 1234")]
    [InlineData("HEAD", "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n", null)]
    [InlineData("GET", "HTTP/1.1 204 No Content\r\n\r\n", null)]
    [InlineData("GET", "HTTP/1.1 304 Not Modified\r\nETag: \"x\"\r\n\r\n", null)]
    [InlineData("GET", "HTTP/1.1 304 Not Modified\r\nContent-Length: 1234\r\n\r\n", null)]
    public async Task Responses_without_a_body_keep_both_connections(string method, string raw, string? length)
    {
        await using var backend = new Backend(c => c.Send(raw));
        await using TestServer server = Start(backend);
        using Client client = await server.ConnectAsync();
        for (int i = 0; i < 3; i++)
        {
            await client.SendAsync($"{method} / HTTP/1.1\r\nHost: a\r\n\r\n");
            string head = await client.ReadUntilAsync("\r\n\r\n");
            if (length is null)
            {
                Assert.DoesNotContain("Content-Length: 0", head, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains(length, head, StringComparison.Ordinal);
            }
        }

        Assert.Equal(1, backend.Connections);
    }

    [Fact]
    public async Task Filters_headers()
    {
        await using var backend = new Backend(c => c.Reply("x", "X-A: 1\r\nX-B: 2\r\nX-Accel-Charset: z\r\nConnection: X-Hop\r\nX-Hop: 1\r\nKeep-Alive: x\r\nSet-Cookie: a\r\nSet-Cookie: b\r\nETag: \"t\"\r\nLast-Modified: Mon, 01 Jan 2024 00:00:00 GMT\r\n"));
        await using TestServer server = Start(backend, "proxy_hide_header X-A; proxy_pass_header X-Accel-Charset;");
        string response = await server.ExchangeAsync(Get);
        Assert.DoesNotContain("X-A:", response, StringComparison.Ordinal);
        Assert.DoesNotContain("X-Hop", response, StringComparison.Ordinal);
        Assert.DoesNotContain("Keep-Alive", response, StringComparison.Ordinal);
        Assert.Contains("X-B: 2\r\nX-Accel-Charset: z\r\nSet-Cookie: a\r\nSet-Cookie: b\r\nETag: \"t\"\r\nLast-Modified: Mon, 01 Jan 2024 00:00:00 GMT\r\n", response, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "http://B/x", "/x")]
    [InlineData("", "http://other/x", "http://other/x")]
    [InlineData("", "/relative", "/relative")]
    [InlineData("proxy_redirect off;", "http://B/x", "http://B/x")]
    [InlineData("proxy_redirect http://other/ https://$host/o/;", "http://other/x", "https://shop.example/o/x")]
    [InlineData("proxy_redirect ~^http://(\\w+)/(.*)$ /$1/$2;", "http://other/x", "/other/x")]
    public async Task Changes_redirects(string settings, string location, string expected)
    {
        Backend? backend = null;
        await using Backend own = backend = new Backend(c => c.Reply("", $"Location: {location.Replace("B", backend!.Address, StringComparison.Ordinal)}\r\n", "302 Found"));
        await using TestServer server = Start(backend, settings);
        Assert.Contains($"\r\nLocation: {expected.Replace("B", backend.Address, StringComparison.Ordinal)}\r\n", await server.ExchangeAsync(Get), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Changes_redirects_back_to_the_location()
    {
        Backend? backend = null;
        await using Backend own = backend = new Backend(c => c.Reply("", $"Location: http://{backend!.Address}/new/x\r\n", "302 Found"));
        await using TestServer server = Start($"location /app/ {{ proxy_pass http://{backend.Address}/new/; }}");
        Assert.Contains("\r\nLocation: /app/x\r\n", await server.ExchangeAsync(Request("/app/")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Lets_the_application_choose_a_file()
    {
        await using var backend = new Backend(c => c.Reply("not this", "X-Accel-Redirect: /files/a%20b.txt\r\nContent-Disposition: attachment\r\nX-Other: 1\r\n"));
        await using TestServer server = Start($"location / {{ proxy_pass http://{backend.Address}; }} location /files/ {{ internal; root DIR; }}");
        Directory.CreateDirectory(Path.Combine(server.Folder, "files"));
        await File.WriteAllTextAsync(Path.Combine(server.Folder, "files", "a b.txt"), "the file");
        string response = await server.ExchangeAsync(Request("/", "Content-Length: 2\r\n", "POST", "xy"));
        Assert.Equal("the file", Body(response));
        Assert.Contains("Content-Disposition: attachment", response, StringComparison.Ordinal);
        Assert.DoesNotContain("X-Other", response, StringComparison.Ordinal);
        Assert.Equal("404", Status(await server.ExchangeAsync(Request("/files/a%20b.txt"))));
    }

    [Theory]
    [InlineData("/../../secret", "502")]
    [InlineData("nonsense", "502")]
    [InlineData("/loop", "500")]
    public async Task Checks_the_path_the_application_chooses(string target, string status)
    {
        await using var backend = new Backend(c => c.Reply("", $"X-Accel-Redirect: {target}\r\n"));
        await using TestServer server = Start(backend);
        Assert.Equal(status, Status(await server.ExchangeAsync(Get)));
    }

    [Fact]
    public async Task Replaces_error_pages()
    {
        await using var backend = new Backend(c => c.Reply("internal details", "WWW-Authenticate: Basic\r\n", c.Request.Line.Contains("401", StringComparison.Ordinal) ? "401 No" : "500 Oops"));
        await using TestServer server = Start($"error_page 500 401 /sorry; location / {{ proxy_pass http://{backend.Address}; proxy_intercept_errors on; }} location = /sorry {{ return 200 sorry; }} location /plain {{ proxy_pass http://{backend.Address}; }}");
        string response = await server.ExchangeAsync(Get);
        Assert.Equal("500", Status(response));
        Assert.Equal("sorry", Body(response));
        Assert.Equal("internal details", Body(await server.ExchangeAsync(Request("/plain"))));
    }

    [Theory]
    [InlineData("")]
    [InlineData("proxy_buffering on; proxy_buffers 4 16k;")]
    public async Task Large_responses_arrive_unchanged(string settings)
    {
        string body = string.Concat(Enumerable.Range(0, 1_000_000).Select(i => i % 10));
        await using var backend = new Backend(c => c.Request.Line.Contains("chunked", StringComparison.Ordinal)
            ? c.Send($"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n{string.Concat(body.Chunk(33_333).Select(p => $"{p.Length:x}\r\n{new string(p)}\r\n"))}0\r\n\r\n")
            : c.Reply(body));
        await using TestServer server = Start(backend, settings);
        Assert.Equal(body, Body(await server.ExchangeAsync(Request("/"))));
        Assert.Equal(body, Chunks(Body(await server.ExchangeAsync(Request("/chunked")))));
        Assert.Equal(1, backend.Connections);
    }

    /// <summary>One of the two things that this phase must prove.</summary>
    [Theory]
    [InlineData("", 1)]
    [InlineData("proxy_buffering on; proxy_buffers 8 16k;", 8)]
    public async Task A_slow_client_cannot_make_memory_grow(string settings, int buffers)
    {
        const int Clients = 20;
        long sent = 0;
        await using var backend = new Backend(async c =>
        {
            await c.Send("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n");
            string chunk = "10000\r\n" + new string('x', 0x10000) + "\r\n";
            while (true)
            {
                await c.Send(chunk);
                Interlocked.Add(ref sent, chunk.Length);
            }
        });
        await using TestServer server = Start(backend, settings);
        var clients = new List<Client>();
        for (int i = 0; i < Clients; i++)
        {
            Client client = await server.ConnectAsync();
            client.Socket.ReceiveBufferSize = 4096;
            await client.SendAsync(Get);
            clients.Add(client);
        }

        // Wait until nothing moves any more: every buffer on the way is full.
        long before = -1;
        for (int i = 0; i < 100 && (before != Interlocked.Read(ref sent) || before == 0); i++)
        {
            before = Interlocked.Read(ref sent);
            await Task.Delay(300);
        }

        Assert.Equal(before, Interlocked.Read(ref sent));

        // For each request: input and output of the client, one for the other server, and what is read ahead.
        Assert.InRange(server.Buffers.Rented, Clients, Clients * (3 + buffers));
        Assert.InRange(server.Budget.UsedBy(MemoryUse.Buffers), 0, Clients * (3 + buffers) * BufferPool.MediumBytes * 2);
        clients.ForEach(c => c.Dispose());
        await TestServer.Eventually(() => backend.Open == 0, "the other server's work ends with the client");
    }

    [Theory]
    [InlineData("")]
    [InlineData("proxy_buffering on;")]
    public async Task Work_ends_when_the_client_leaves(string settings)
    {
        await using var backend = new Backend(async c =>
        {
            if (c.Request.Line.Contains("body", StringComparison.Ordinal))
            {
                await c.Send("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n1\r\nx\r\n");
            }

            Assert.Equal(0, await c.Stream.ReadAsync(new byte[1]));
            c.Keep = false;
        });
        await using TestServer server = Start(backend, settings, "log_format short \"$status $upstream_status\"; ");
        foreach (string path in (string[])["/", "/body"])
        {
            Client client = await server.ConnectAsync();
            await client.SendAsync(Request(path));
            await TestServer.Eventually(() => backend.Open == 1, "the request arrived");
            await Task.Delay(100);
            var clock = Stopwatch.StartNew();
            client.Dispose();
            await TestServer.Eventually(() => backend.Open == 0, "the request was given up");
            Assert.InRange(clock.ElapsedMilliseconds, 0, 4000);
        }

        await TestServer.Eventually(() => server.AccessLog.Contains("|499|", StringComparison.Ordinal), "logged as given up");
        Assert.DoesNotContain("[error]", server.ErrorLog, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Parts_arrive_as_they_are_sent()
    {
        var next = new SemaphoreSlim(0);
        await using var backend = new Backend(async c =>
        {
            await c.Send("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\n\r\n");
            for (int i = 0; i < 3; i++)
            {
                await c.Send($"7\r\nevent {i}\r\n");
                await next.WaitAsync();
            }

            await c.Send("0\r\n\r\n");
        });
        await using TestServer server = Start(backend);
        using Client client = await server.ConnectAsync();
        await client.SendAsync(Get);
        for (int i = 0; i < 3; i++)
        {
            await client.ReadUntilAsync($"event {i}");
            next.Release();
        }

        Assert.EndsWith("0\r\n\r\n", await client.ReadToEndAsync(), StringComparison.Ordinal);
    }
}
