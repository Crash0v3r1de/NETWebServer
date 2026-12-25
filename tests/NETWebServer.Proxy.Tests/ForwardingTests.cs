using System.Text;
using NETWebServer.Http.Server.Tests;

namespace NETWebServer.Proxy.Tests;

/// <summary>What the other server gets to see.</summary>
public sealed class ForwardingTests : ProxyTest
{
    [Fact]
    public async Task Writes_a_new_head()
    {
        await using var backend = new Backend(c => c.Reply("hello", "Content-Type: text/plain\r\nX-App: 1\r\nServer: secret/1.0\r\nX-Accel-Expires: 5\r\n"));
        await using TestServer server = Start(backend);
        string response = await server.ExchangeAsync(Request("/a/b?c=d", "Accept: */*\r\n"));
        Assert.Equal(
            $"GET /a/b?c=d HTTP/1.1\r\nHost: {backend.Address}\r\nAccept: */*\r\nX-Forwarded-For: 127.0.0.1\r\nX-Forwarded-Proto: http\r\nX-Forwarded-Host: shop.example\r\n\r\n",
            backend.Last.Head);
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", response, StringComparison.Ordinal);
        Assert.Contains("\r\nContent-Type: text/plain\r\n", response, StringComparison.Ordinal);
        Assert.Contains("\r\nX-App: 1\r\n", response, StringComparison.Ordinal);
        Assert.Contains("\r\nContent-Length: 5\r\n", response, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", response, StringComparison.Ordinal);
        Assert.DoesNotContain("Accel", response, StringComparison.Ordinal);
        Assert.Equal("hello", Body(response));
    }

    [Fact]
    public async Task Drops_headers_that_are_not_for_the_other_server()
    {
        await using var backend = new Backend();
        await using TestServer server = Start(backend);
        await server.ExchangeAsync(
            "GET / HTTP/1.1\r\nHost: shop.example\r\nConnection: close, X-Secret\r\nX-Secret: 1\r\nKeep-Alive: 5\r\nTE: trailers\r\nTrailer: X\r\n"
            + "Proxy: http://evil\r\nProxy-Connection: x\r\nProxy-Authorization: x\r\nUpgrade: h2c\r\nHTTP2-Settings: x\r\nExpect: 100-continue\r\n"
            + "X-Forwarded-For: 6.6.6.6\r\nX-Forwarded-Proto: https\r\nX-Forwarded-Host: evil\r\nX-Forwarded-User: admin\r\nX-Real-IP: 6.6.6.6\r\nForwarded: for=6.6.6.6\r\n"
            + "X_Forwarded_For: 6.6.6.6\r\nX.Dot: 1\r\nX-Good: 1\r\n\r\n");
        Assert.Equal(
            $"GET / HTTP/1.1\r\nHost: {backend.Address}\r\nX-Good: 1\r\nX-Forwarded-For: 127.0.0.1\r\nX-Forwarded-Proto: http\r\nX-Forwarded-Host: shop.example\r\n\r\n",
            backend.Last.Head);
    }

    [Theory]
    [InlineData("location / { proxy_pass http://B; }", "/a%2Fb/%41?x=%20", "/a%2Fb/%41?x=%20")]
    [InlineData("location / { proxy_pass http://B; }", "/a/../b", "/b")]
    [InlineData("location / { proxy_pass http://B; }", "/a//b", "/a/b")]
    [InlineData("location / { proxy_pass http://B; }", "/a/%2e%2e/b%3Fc?d", "/b%3Fc?d")]
    [InlineData("location / { proxy_pass http://B/; }", "/a%20b?q", "/a%20b?q")]
    [InlineData("location /app/ { proxy_pass http://B/; }", "/app/x?y=1", "/x?y=1")]
    [InlineData("location /app/ { proxy_pass http://B/new/; }", "/app/x%2Fy", "/new/x/y")]
    [InlineData("location /app/ { proxy_pass http://B/new/; }", "/app/%25%c3%a4", "/new/%25%C3%A4")]
    [InlineData("location /app/ { proxy_pass http://B; }", "/app/x", "/app/x")]
    [InlineData("location /app/ { rewrite ^/app/(.*)$ /changed/$1 break; proxy_pass http://B; }", "/app/x%20?y", "/changed/x%20?y")]
    [InlineData("location /app/ { rewrite ^/app/(.*)$ /changed/$1 break; proxy_pass http://B/lost/; }", "/app/x", "/changed/x")]
    [InlineData("location ~ ^/u/(\\d+)$ { proxy_pass http://B/user?id=$1; }", "/u/42", "/user?id=42")]
    [InlineData("location / { proxy_pass http://B$request_uri; }", "/a?b", "/a?b")]
    [InlineData("location / { set $x http://B; proxy_pass $x; }", "/a%2Fb", "/a%2Fb")]
    public async Task Sends_the_right_path(string location, string target, string expected)
    {
        await using var backend = new Backend();
        await using TestServer server = Start(location.Replace("B", backend.Address, StringComparison.Ordinal));
        Assert.Equal("200", Status(await server.ExchangeAsync(Request(target))));
        Assert.Equal($"GET {expected} HTTP/1.1", backend.Last.Line);
    }

    [Theory]
    [InlineData("http://B/a b")]
    [InlineData("http://B/$arg_x")]
    public async Task Refuses_a_path_that_would_break_the_request_line(string address)
    {
        // "$1" of a decoded path holds real line ends.
        await using var backend = new Backend();
        await using TestServer server = Start($"location ~ ^/(.*)$ {{ set $v \"$1\"; proxy_pass \"{address.Replace("B", backend.Address, StringComparison.Ordinal).Replace("$arg_x", "$v", StringComparison.Ordinal).Replace("a b", "$v", StringComparison.Ordinal)}\"; }}");
        string response = await server.ExchangeAsync(Request("/x%20HTTP/1.1%0d%0aX-Evil:%201%0d%0a%0d%0a"));
        Assert.Contains(Status(response), (string[])["400", "500"]);
        Assert.Empty(backend.Requests);
    }

    [Fact]
    public async Task Sets_headers()
    {
        await using var backend = new Backend();
        await using TestServer server = Start(backend, """
            proxy_set_header Host $host; proxy_set_header X-Real-IP $remote_addr; proxy_set_header Accept "";
            proxy_set_header X-Empty $arg_none; proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
            proxy_set_header X-Forwarded-Host ""; proxy_set_header X-Where $proxy_host:$proxy_port; proxy_method PUT; proxy_set_body "id=$arg_id";
            """);
        await server.ExchangeAsync(Request("/?id=7", "Accept: x\r\nX-Real-IP: 6.6.6.6\r\n"));
        Assert.Equal(
            $"PUT /?id=7 HTTP/1.1\r\nHost: shop.example\r\nX-Real-IP: 127.0.0.1\r\nX-Forwarded-For: 127.0.0.1\r\nX-Where: {backend.Address}:{backend.Port}\r\nX-Forwarded-Proto: http\r\nContent-Length: 4\r\n\r\n",
            backend.Last.Head);
        Assert.Equal("id=7", backend.Last.Body);
    }

    [Fact]
    public async Task Never_lets_a_value_add_a_header()
    {
        await using var backend = new Backend();
        await using TestServer server = Start($"location ~ ^/(.*)$ {{ proxy_set_header X-Name $1; proxy_pass http://{backend.Address}; }}");
        Assert.Equal("400", Status(await server.ExchangeAsync(Request("/a%0d%0aX-Evil:%201"))));
        Assert.Empty(backend.Requests);
    }

    [Fact]
    public async Task Believes_a_trusted_proxy()
    {
        await using var backend = new Backend();
        await using TestServer server = Start($"set_real_ip_from 127.0.0.1; real_ip_header X-Forwarded-For; location / {{ proxy_pass http://{backend.Address}; }} location /log {{ return 200 $remote_addr; }}");
        await server.ExchangeAsync(Request("/", "X-Forwarded-For: 6.6.6.6, 203.0.113.9\r\nX-Forwarded-Proto: https\r\nX-Forwarded-Host: www.example\r\n"));
        Assert.Equal("6.6.6.6, 203.0.113.9, 127.0.0.1", backend.Last.Header("X-Forwarded-For"));
        Assert.Equal("https", backend.Last.Header("X-Forwarded-Proto"));
        Assert.Equal("www.example", backend.Last.Header("X-Forwarded-Host"));

        // Only the last address was added by the proxy. The others are what the client claimed.
        Assert.Equal("203.0.113.9", Body(await server.ExchangeAsync(Request("/log", "X-Forwarded-For: 6.6.6.6, 203.0.113.9\r\n"))));
        Assert.Equal("127.0.0.1", Body(await server.ExchangeAsync(Request("/log", "X-Forwarded-For: nonsense\r\n"))));
        Assert.Equal("127.0.0.1", Body(await server.ExchangeAsync(Request("/log"))));
    }

    [Theory]
    [InlineData("Content-Length: 5\r\n", "hello", "5", null)]
    [InlineData("Transfer-Encoding: chunked\r\n", "3\r\nhel\r\n2;ext=1\r\nlo\r\n0\r\nX-Trailer: 1\r\n\r\n", "5", null)]
    public async Task Frames_small_bodies_again(string headers, string body, string? length, string? encoding)
    {
        await using var backend = new Backend();
        await using TestServer server = Start(backend);
        Assert.Equal("200", Status(await server.ExchangeAsync(Request("/", headers, "POST", body))));
        Assert.Equal("hello", backend.Last.Body);
        Assert.Equal(length, backend.Last.Header("Content-Length"));
        Assert.Equal(encoding, backend.Last.Header("Transfer-Encoding"));
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, "proxy_request_buffering on; client_body_temp_path DIR/bodies;")]
    [InlineData(true, "proxy_request_buffering on; client_body_temp_path DIR/bodies;")]
    public async Task Passes_large_bodies_on(bool chunked, string settings)
    {
        await using var backend = new Backend(c => c.Reply($"{c.Request.Body.Length}"));
        await using TestServer server = Start(backend, settings + " client_max_body_size 5m;");
        string body = string.Concat(Enumerable.Range(0, 400_000).Select(i => $"{i % 7}{i % 3}"));
        string sent = chunked ? string.Concat(body.Chunk(70_001).Select(c => $"{c.Length:x}\r\n{new string(c)}\r\n")) + "0\r\n\r\n" : body;
        string response = await server.ExchangeAsync(Request("/", chunked ? "Transfer-Encoding: chunked\r\n" : $"Content-Length: {body.Length}\r\n", "POST", sent));
        Assert.Equal("800000", Body(response));
        Assert.Equal(body, backend.Last.Body);
        Assert.Equal(chunked && settings.Length == 0 ? "chunked" : null, backend.Last.Header("Transfer-Encoding"));
        if (settings.Length > 0)
        {
            await TestServer.Eventually(() => Directory.GetFiles(Path.Combine(server.Folder, "bodies")).Length == 0, "the file is deleted");
        }
    }

    [Fact]
    public async Task Does_not_pass_on_a_body_that_is_too_large()
    {
        await using var backend = new Backend { ReadsBody = false };
        await using TestServer server = Start(backend, "client_max_body_size 1k;");
        Assert.Equal("413", Status(await server.ExchangeAsync(Request("/", "Content-Length: 2000\r\n", "POST"))));
        Assert.Equal("413", Status(await server.ExchangeAsync(Request("/", "Transfer-Encoding: chunked\r\n", "POST", "800\r\n" + new string('x', 0x800)))));
        Assert.Empty(backend.Requests);
    }

    /// <summary>
    /// Each of these is read in different ways by different servers. The other server must get
    /// exactly one request that means what this server has checked, or nothing.
    /// </summary>
    [Theory]
    [InlineData("Content-Length: 6\r\nTransfer-Encoding: chunked\r\n", "0\r\n\r\nG")]
    [InlineData("Transfer-Encoding: chunked\r\nContent-Length: 4\r\n", "5c\r\n")]
    [InlineData("Transfer-Encoding: xchunked\r\nContent-Length: 4\r\n", "abcd")]
    [InlineData("Transfer-Encoding : chunked\r\n", "0\r\n\r\n")]
    [InlineData("Transfer-Encoding: chunked\r\nTransfer-Encoding: x\r\n", "0\r\n\r\n")]
    [InlineData("Transfer-Encoding:\u000bchunked\r\n", "0\r\n\r\n")]
    [InlineData("X: x\nTransfer-Encoding: chunked\r\n", "0\r\n\r\n")]
    [InlineData("X: x\r\n Transfer-Encoding: chunked\r\n", "0\r\n\r\n")]
    [InlineData("Content-Length: 5\r\nContent-Length: 0\r\n", "GET /")]
    [InlineData("Content-Length: +5\r\n", "hello")]
    [InlineData("Content-Length: 5 5\r\n", "hello")]
    [InlineData("Content-Length: 0x5\r\n", "hello")]
    [InlineData("Transfer-Encoding: chunked\r\n", "5\nhello\r\n0\r\n\r\n")]
    [InlineData("Transfer-Encoding: chunked\r\n", "5;a\nb\r\nhello\r\n0\r\n\r\n")]
    [InlineData("Transfer-Encoding: chunked\r\n", "0x5\r\nhello\r\n0\r\n\r\n")]
    [InlineData("Transfer-Encoding: chunked\r\n", "5\r\nhelloXX0\r\n\r\n")]
    [InlineData("Transfer-Encoding: chunked\r\n", "10000000000000005\r\nhello\r\n0\r\n\r\n")]
    [InlineData("Content\u0000-Length: 5\r\n", "hello")]
    public async Task Refuses_requests_with_two_meanings(string headers, string body)
    {
        await LocalTraffic.RequireUnalteredAsync();
        await using var backend = new Backend();
        await using TestServer server = Start(backend);
        string response = await server.ExchangeAsync($"POST / HTTP/1.1\r\nHost: shop.example\r\n{headers}\r\n{body}GET /smuggled HTTP/1.1\r\nHost: shop.example\r\n\r\n");
        Assert.Contains(Status(response), (string[])["400", "501"]);
        Assert.Empty(backend.Requests);
    }

    [Fact]
    public async Task Keeps_pipelined_requests_apart()
    {
        await using var backend = new Backend(c => c.Reply($"{c.Request.Line}|{c.Request.Body}"));
        await using TestServer server = Start(backend);
        string response = await server.ExchangeAsync(
            "POST /1 HTTP/1.1\r\nHost: a\r\nContent-Length: 41\r\n\r\nGET /smuggled HTTP/1.1\r\nHost: evil\r\n\r\n123"
            + "POST /2 HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\n\r\n3\r\nabc\r\n0\r\n\r\n" + Request("/3"));
        Assert.Equal(["POST /1 HTTP/1.1", "POST /2 HTTP/1.1", "GET /3 HTTP/1.1"], backend.Requests.Select(r => r.Line));
        Assert.EndsWith("GET /3 HTTP/1.1|", response, StringComparison.Ordinal);
        Assert.Equal(1, backend.Connections);
    }

    [Fact]
    public async Task Answers_that_come_before_the_body_ends_are_passed_on()
    {
        await using var backend = new Backend(async c =>
        {
            // As servers do it: without reading the rest, the answer could get lost on the way.
            await c.Raw("HTTP/1.1 401 No\r\nContent-Length: 4\r\nConnection: close\r\n\r\nstop");
            await c.Stream.CopyToAsync(Stream.Null);
        }) { ReadsBody = false };
        await using TestServer server = Start(backend, "client_max_body_size 100m;");
        using Client client = await server.ConnectAsync();
        await client.SendAsync(Request("/", "Content-Length: 50000000\r\n", "POST"));
        Task sending = Task.Run(async () =>
        {
            for (int i = 0; i < 400; i++)
            {
                await client.SendAsync(new string('x', 10_000));
                await Task.Delay(5);
            }
        });
        Assert.Contains("401", await client.ReadUntilAsync("\r\n"), StringComparison.Ordinal);
        client.Dispose();
        await Assert.ThrowsAnyAsync<Exception>(() => sending);
    }

    [Fact]
    public async Task Sends_bytes_of_any_value_unchanged()
    {
        string all = string.Concat(Enumerable.Range(0, 256).Select(i => (char)i));
        await using var backend = new Backend(c => c.Reply(c.Request.Body));
        await using TestServer server = Start(backend);
        string response = await server.ExchangeAsync(Request("/", $"Content-Length: 256\r\nX-High: \u00ff\r\n", "POST", all));
        Assert.Equal(all, Body(response));
        Assert.Equal("\u00ff", backend.Last.Header("X-High"));
        Assert.Equal(Encoding.Latin1.GetByteCount(all), backend.Last.Body.Length);
    }
}
