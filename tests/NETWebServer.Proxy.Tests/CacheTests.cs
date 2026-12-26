using NETWebServer.Http.Server.Tests;

namespace NETWebServer.Proxy.Tests;

/// <summary>What the cache answers, what it stores and what it must not store.</summary>
public sealed class CacheTests : ProxyTest
{
    private const string Fresh = "Cache-Control: max-age=60\r\n";

    private static TestServer StartCached(Backend backend, string settings = "", string path = "") =>
        Start($"location / {{ proxy_pass http://{backend.Address}; proxy_cache main; add_header X-Cache $upstream_cache_status always; {settings} }}",
            $"proxy_cache_path cache levels=1:2 keys_zone=main:1m max_size=100m {path};");

    /// <summary>Every answer has the number of the request at the backend.</summary>
    private static Backend Counting(string headers = Fresh, string status = "200 OK")
    {
        int count = 0;
        return new Backend(c => c.Reply($"body {Interlocked.Increment(ref count)}", headers, status));
    }

    private static string Cache(string response)
    {
        int start = response.IndexOf("X-Cache: ", StringComparison.Ordinal);
        return start < 0 ? "" : response[(start + 9)..response.IndexOf('\r', start)];
    }

    private static async Task<string> AskAsync(TestServer server, string headers = "", string target = "/a", string method = "GET", string body = "")
    {
        string response = await server.ExchangeAsync(Request(target, headers, method, body));
        return $"{Status(response)} {Cache(response)} {(response.Contains("chunked", StringComparison.Ordinal) ? Chunks(Body(response)) : Body(response))}";
    }

    [Fact]
    public async Task Answers_from_the_cache_with_all_headers()
    {
        await using var backend = Counting(Fresh + "Content-Type: text/x\r\nETag: \"v1\"\r\nX-Own: 1\r\nX-Two: a\r\nX-Two: b\r\nConnection: x-hop\r\nX-Hop: 1\r\n");
        await using TestServer server = StartCached(backend);
        Assert.Equal("200 MISS body 1", await AskAsync(server));
        string hit = await server.ExchangeAsync(Request("/a"));
        Assert.Equal("HIT", Cache(hit));
        Assert.Equal("body 1", Body(hit));
        foreach (string line in (string[])["Content-Type: text/x", "ETag: \"v1\"", "X-Own: 1", "X-Two: a", "X-Two: b", "Age: 0", "Content-Length: 6", "Accept-Ranges: bytes"])
        {
            Assert.Single(hit.Split("\r\n"), line);
        }

        Assert.DoesNotContain("X-Hop", hit, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("200 MISS body 2", await AskAsync(server, target: "/a?x"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Cache-Control: no-store, max-age=60\r\n")]
    [InlineData("Cache-Control: private, max-age=60\r\n")]
    [InlineData("Cache-Control: max-age=60\r\nCache-Control: No-Cache\r\n")]
    [InlineData("Cache-Control: max-age=0\r\n")]
    [InlineData("Cache-Control: max-age=60\r\nSet-Cookie: id=1\r\n")]
    [InlineData("Cache-Control: max-age=60\r\nVary: *\r\n")]
    [InlineData("Expires: Thu, 01 Jan 1970 00:00:00 GMT\r\n")]
    [InlineData("X-Accel-Expires: 0\r\nCache-Control: max-age=60\r\n")]
    [InlineData("Cache-Control: max-age=60\r\nX-Accel-Buffering: no\r\n")]
    [InlineData("Cache-Control: max-age=60\r\nContent-Type: text/event-stream\r\n")]
    [InlineData("Cache-Control: max-age=60\r\nAge: 60\r\n")]
    [InlineData("Cache-Control: max-age=60\r\nAge: 60, 0\r\n")]
    [InlineData("Cache-Control: max-age=60\r\nAge: 60\r\nAge: 0\r\n")]
    public async Task Does_not_store(string headers)
    {
        await using var backend = Counting(headers);
        await using TestServer server = StartCached(backend);
        Assert.Equal("200 MISS body 1", await AskAsync(server));
        Assert.Equal("200 MISS body 2", await AskAsync(server));
    }

    [Theory]
    [InlineData("X-Accel-Expires: 60\r\nCache-Control: no-store\r\n")]
    [InlineData("Cache-Control: s-maxage=60, max-age=0\r\n")]
    [InlineData("Expires: Thu, 31 Dec 2099 00:00:00 GMT\r\n")]
    [InlineData("Cache-Control: max-age=60\r\nAge: 0\r\nAge: 60\r\n")]
    public async Task Stores_if_the_server_says_so(string headers)
    {
        await using var backend = Counting(headers);
        await using TestServer server = StartCached(backend);
        await AskAsync(server);
        Assert.Equal("200 HIT body 1", await AskAsync(server));
    }

    [Fact]
    public async Task Uses_configured_times()
    {
        await using var backend = Counting("", "404 Not Found");
        await using TestServer server = StartCached(backend, "proxy_cache_valid 200 0; proxy_cache_valid any 1m;");
        await AskAsync(server);
        Assert.Equal("404 HIT body 1", await AskAsync(server));
    }

    [Fact]
    public async Task Keeps_clients_apart_by_name_and_authorization()
    {
        await using var backend = new Backend(c => c.Reply(c.Request.Header("X-Forwarded-Host") + c.Request.Header("Authorization"), Fresh));
        await using TestServer server = StartCached(backend);
        Assert.Equal("200 MISS shop.example", await AskAsync(server));
        string other = await server.ExchangeAsync("GET /a HTTP/1.1\r\nHost: evil.example\r\nConnection: close\r\n\r\n");
        Assert.Equal("evil.example", Body(other));
        Assert.Equal("200 HIT shop.example", await AskAsync(server));

        // Neither may it get the stored answer, nor may others get this one.
        Assert.Equal("200 MISS shop.exampleBasic x", await AskAsync(server, "Authorization: Basic x\r\n"));
        Assert.Equal("200 MISS shop.exampleBasic x", await AskAsync(server, "Authorization: Basic x\r\n", "/b"));
        Assert.Equal("200 MISS shop.example", await AskAsync(server, target: "/b"));
        Assert.Equal("200 HIT shop.example", await AskAsync(server));
    }

    [Fact]
    public async Task Public_answers_are_for_everybody()
    {
        await using var backend = Counting("Cache-Control: public, max-age=60\r\n");
        await using TestServer server = StartCached(backend);
        await AskAsync(server, "Authorization: Basic x\r\n");
        Assert.Equal("200 HIT body 1", await AskAsync(server));
        Assert.Equal("200 HIT body 1", await AskAsync(server, "Authorization: Basic y\r\n"));
    }

    [Fact]
    public async Task Leaves_out_headers_that_could_poison_the_cache()
    {
        await using var backend = Counting();
        await using TestServer server = StartCached(backend);
        await AskAsync(server, "X-Original-URL: /evil\r\nX-HTTP-Method-Override: DELETE\r\nRange: bytes=0-1\r\nIf-None-Match: \"x\"\r\nX-Other: 1\r\n");
        Assert.DoesNotContain("evil", backend.Last.Head, StringComparison.Ordinal);
        Assert.Null(backend.Last.Header("X-HTTP-Method-Override"));
        Assert.Null(backend.Last.Header("Range"));
        Assert.Null(backend.Last.Header("If-None-Match"));
        Assert.Equal("1", backend.Last.Header("X-Other"));
        Assert.Equal("200 HIT body 1", await AskAsync(server));
    }

    [Fact]
    public async Task Answers_conditions_and_ranges_itself()
    {
        await using var backend = Counting(Fresh + "ETag: \"v1\"\r\nLast-Modified: Thu, 01 Jan 2026 00:00:00 GMT\r\n");
        await using TestServer server = StartCached(backend);

        // Already for the request that fills the cache.
        string first = await server.ExchangeAsync(Request("/a", "Range: bytes=1-3\r\n"));
        Assert.Equal("206", Status(first));
        Assert.Contains("Content-Range: bytes 1-3/6\r\n", first, StringComparison.Ordinal);
        Assert.Equal("ody", Body(first));
        Assert.Equal("206 HIT y 1", await AskAsync(server, "Range: bytes=-3\r\n"));
        string unchanged = await server.ExchangeAsync(Request("/a", "If-None-Match: \"v1\"\r\n"));
        Assert.Equal("304", Status(unchanged));
        Assert.Equal("", Body(unchanged));
        Assert.Contains("ETag: \"v1\"\r\n", unchanged, StringComparison.Ordinal);
        Assert.Equal("304 HIT ", await AskAsync(server, "If-Modified-Since: Thu, 01 Jan 2026 00:00:00 GMT\r\n"));
        Assert.StartsWith("416", await AskAsync(server, "Range: bytes=100-\r\n"), StringComparison.Ordinal);
        Assert.Single(backend.Requests);
    }

    [Fact]
    public async Task Head_fills_the_cache_for_get()
    {
        await using var backend = Counting();
        await using TestServer server = StartCached(backend);
        string head = await server.ExchangeAsync(Request("/a", method: "HEAD"));
        Assert.Contains("Content-Length: 6\r\n", head, StringComparison.Ordinal);
        Assert.Equal("", Body(head));
        Assert.Equal("200 HIT body 1", await AskAsync(server));
        Assert.Equal("200 HIT ", await AskAsync(server, method: "HEAD"));
        Assert.StartsWith("GET", backend.Last.Line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Keeps_variants_apart()
    {
        await using var backend = new Backend(c => c.Reply("in " + c.Request.Header("Accept-Language"), Fresh + "Vary: Accept-Language, X-Forwarded-Proto\r\n"));
        await using TestServer server = StartCached(backend);
        Assert.Equal("200 MISS in de", await AskAsync(server, "Accept-Language: de\r\n"));
        Assert.Equal("200 MISS in en", await AskAsync(server, "Accept-Language: en\r\n"));
        Assert.Equal("200 MISS in ", await AskAsync(server));
        Assert.Equal("200 HIT in de", await AskAsync(server, "Accept-Language: de\r\n"));
        Assert.Equal("200 HIT in en", await AskAsync(server, "Accept-Language: en\r\n"));
        Assert.Equal("200 HIT in ", await AskAsync(server));
    }

    [Fact]
    public async Task A_change_deletes_every_variant()
    {
        int version = 1;
        await using var backend = new Backend(c =>
        {
            version += c.Request.Line.StartsWith("POST", StringComparison.Ordinal) ? 1 : 0;
            return c.Reply($"v{version}", Fresh + "Vary: Accept-Language\r\n");
        });
        await using TestServer server = StartCached(backend);
        await AskAsync(server, "Accept-Language: de\r\n");
        await AskAsync(server, "Accept-Language: en\r\n");
        await server.ExchangeAsync(Request("/a", "Content-Length: 1\r\n", "POST", "x"));
        Assert.Equal("200 MISS v2", await AskAsync(server, "Accept-Language: de\r\n"));
        Assert.Equal("200 MISS v2", await AskAsync(server, "Accept-Language: en\r\n"));
    }

    [Theory]
    [InlineData("ETag: \"v1\"\r\n", "If-None-Match")]
    [InlineData("Last-Modified: Thu, 01 Jan 2026 00:00:00 GMT\r\n", "If-Modified-Since")]
    public async Task Asks_if_an_old_response_is_still_valid(string validator, string condition)
    {
        await using var backend = new Backend(c => c.Request.Header(condition) is { } sent && validator.Contains(sent, StringComparison.Ordinal)
            ? c.Send("HTTP/1.1 304 Not Modified\r\nCache-Control: max-age=60\r\n\r\n")
            : c.Reply("content", "Cache-Control: max-age=1\r\n" + validator));
        await using TestServer server = StartCached(backend);
        await AskAsync(server);
        await Task.Delay(2100);
        Assert.Equal("200 REVALIDATED content", await AskAsync(server));
        await Task.Delay(1100);
        Assert.Equal("200 HIT content", await AskAsync(server));
        Assert.Equal(2, backend.Requests.Count);

        // The connection is still good after an answer without a body.
        Assert.Equal(1, backend.Connections);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(200_000)]
    public async Task Takes_new_headers_from_not_modified(int length)
    {
        string content = new('x', length);
        await using var backend = new Backend(c => c.Request.Header("If-None-Match") is null
            ? c.Reply(content, "Cache-Control: max-age=1\r\nETag: \"v1\"\r\nX-Old: 1\r\nX-Rule: a\r\nX-Rule: b\r\nDate: Thu, 01 Jan 2026 00:00:00 GMT\r\n")
            : c.Send("HTTP/1.1 304 Not Modified\r\nCache-Control: max-age=60\r\nX-Rule: c\r\nContent-Encoding: gzip\r\nETag: \"v1\"\r\nDate: Fri, 02 Jan 2026 00:00:00 GMT\r\n\r\n"));
        await using TestServer server = StartCached(backend);
        Assert.Contains("\r\nDate: Thu, 01 Jan 2026 00:00:00 GMT\r\n", await server.ExchangeAsync(Request("/a")), StringComparison.Ordinal);
        await Task.Delay(1100);
        foreach (string status in (string[])["REVALIDATED", "HIT", "HIT"])
        {
            string response = await server.ExchangeAsync(Request("/a"));
            Assert.Equal(status, Cache(response));
            Assert.Equal(content, Body(response));
            Assert.Equal(
                ["Cache-Control: max-age=60", "Date: Fri, 02 Jan 2026 00:00:00 GMT", "ETag: \"v1\"", "X-Old: 1", "X-Rule: c"],
                response[..response.IndexOf("\r\n\r\n", StringComparison.Ordinal)].Split("\r\n")
                    .Where(l => l.Split(':')[0] is "Cache-Control" or "Date" or "ETag" or "X-Old" or "X-Rule" or "Content-Encoding").Order(StringComparer.Ordinal));
        }

        Assert.Equal(2, backend.Requests.Count);
    }

    [Fact]
    public async Task Sends_old_responses_when_the_server_fails()
    {
        int count = 0;
        await using var backend = new Backend(c => ++count switch
        {
            1 => c.Reply("good", "Cache-Control: max-age=1\r\n"),
            2 => c.Reply("bad", status: "500 Internal Server Error"),
            3 => c.Raw(""),
            4 => c.Raw("nonsense"),
            _ => c.Reply("missing", status: "404 Not Found"),
        });
        await using TestServer server = StartCached(backend, "proxy_cache_use_stale error timeout http_500; proxy_next_upstream off;");
        await AskAsync(server);
        await Task.Delay(1100);
        Assert.Equal("200 STALE good", await AskAsync(server));
        Assert.Equal("200 STALE good", await AskAsync(server));
        Assert.StartsWith("502 EXPIRED", await AskAsync(server), StringComparison.Ordinal);
        Assert.Equal("404 EXPIRED missing", await AskAsync(server));
    }

    [Theory]
    [InlineData("Cache-Control: max-age=1, stale-if-error=60\r\n", "200 STALE good")]
    [InlineData("Cache-Control: max-age=1, stale-if-error=60, must-revalidate\r\n", "503 EXPIRED bad")]
    public async Task Follows_stale_if_error(string headers, string expected)
    {
        int count = 0;
        await using var backend = new Backend(c => ++count == 1 ? c.Reply("good", headers) : c.Reply("bad", status: "503 Service Unavailable"));
        await using TestServer server = StartCached(backend);
        await AskAsync(server);
        await Task.Delay(1100);
        Assert.Equal(expected, await AskAsync(server));
    }

    [Theory]
    [InlineData("Cache-Control: max-age=1, stale-while-revalidate=60\r\n", "")]
    [InlineData("Cache-Control: max-age=1\r\n", "proxy_cache_use_stale updating; proxy_cache_background_update on;")]
    public async Task Refreshes_after_the_answer(string headers, string settings)
    {
        var gate = new SemaphoreSlim(1);
        int count = 0;
        await using var backend = new Backend(async c =>
        {
            await gate.WaitAsync();

            // The second answer stays fresh, however slow the machine is.
            await c.Reply($"body {++count}", count == 1 ? headers : headers.Replace("max-age=1", "max-age=60", StringComparison.Ordinal));
        });
        await using TestServer server = StartCached(backend, settings);
        try
        {
            await AskAsync(server);
            await Task.Delay(1100);

            using Client client = await server.ConnectAsync();
            await client.SendAsync("GET /a HTTP/1.1\r\nHost: shop.example\r\n\r\n");
            string stale = await client.ReadUntilAsync("body 1");
            Assert.Equal("STALE", Cache(stale));

            // The server has not answered yet.
            Assert.Equal("200 UPDATING body 1", await AskAsync(server));
            gate.Release();
            await TestServer.Eventually(() => count == 2, "not refreshed");
            await client.SendAsync("GET /a HTTP/1.1\r\nHost: shop.example\r\n\r\n");
            Assert.Equal("HIT", Cache(await client.ReadUntilAsync("body 2")));
        }
        finally
        {
            // Otherwise a failure would be hidden by the backend, which waits for its last answer.
            gate.Release(100);
        }
    }

    [Fact]
    public async Task Many_misses_at_once_make_one_request()
    {
        await using var backend = new Backend(async c =>
        {
            await Task.Delay(300);
            await c.Reply(new string('x', 5000), Fresh);
        });
        await using TestServer server = StartCached(backend);
        string[] all = await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => server.ExchangeAsync(Request("/a"))));
        Assert.All(all, r => Assert.EndsWith("\r\n\r\n" + new string('x', 5000), r, StringComparison.Ordinal));
        Assert.Single(backend.Requests);
    }

    [Fact]
    public async Task Those_who_wait_go_on_if_the_response_cannot_be_stored()
    {
        await using var backend = new Backend(async c =>
        {
            await Task.Delay(200);
            await c.Reply("private", "Cache-Control: private\r\n");
        });
        await using TestServer server = StartCached(backend, "proxy_cache_lock_timeout 30s;");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => server.ExchangeAsync(Request("/a"))));
        Assert.Equal(20, backend.Requests.Count);
        Assert.InRange(watch.ElapsedMilliseconds, 0, 3000);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stores_large_responses_in_files(bool hasLength)
    {
        string large = string.Concat(Enumerable.Range(0, 60_000).Select(i => $"{i:d6},"));
        await using var backend = new Backend(async c =>
        {
            if (hasLength)
            {
                await c.Reply(large, Fresh);
                return;
            }

            await c.Send($"HTTP/1.1 200 OK\r\n{Fresh}Transfer-Encoding: chunked\r\n\r\n");
            for (int i = 0; i < large.Length; i += 50_000)
            {
                string part = large[i..Math.Min(i + 50_000, large.Length)];
                await c.Send($"{part.Length:x}\r\n{part}\r\n");
            }

            await c.Send("0\r\n\r\n");
        });
        await using TestServer server = StartCached(backend);
        Assert.Equal("200 MISS " + large, await AskAsync(server));
        Assert.Equal("200 HIT " + large, await AskAsync(server));
        Assert.Equal("206 HIT " + large[100_000..300_001], await AskAsync(server, "Range: bytes=100000-300000\r\n"));
        Assert.Single(backend.Requests);
        Assert.Empty(Directory.GetFiles(Path.Combine(server.Folder, "cache"), "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Passes_on_what_is_too_large_to_store()
    {
        string large = string.Concat(Enumerable.Range(0, 60_000).Select(i => $"{i:d6},"));
        await using var backend = new Backend(async c =>
        {
            await c.Raw($"HTTP/1.1 200 OK\r\n{Fresh}\r\n{large}");
        });
        await using TestServer server = Start(
            $"location / {{ proxy_pass http://{backend.Address}; proxy_cache main; add_header X-Cache $upstream_cache_status; }}",
            "proxy_cache_path cache keys_zone=main:1m max_size=400k;");
        Assert.Equal("200 MISS " + large, await AskAsync(server));
        Assert.Equal("200 MISS " + large, await AskAsync(server));
        await TestServer.Eventually(() => Directory.GetFiles(Path.Combine(server.Folder, "cache")).Length == 1, "files are left");
    }

    [Fact]
    public async Task Never_stores_half_a_response()
    {
        int count = 0;
        await using var backend = new Backend(c => ++count == 1
            ? c.Raw($"HTTP/1.1 200 OK\r\n{Fresh}Content-Length: 100000\r\n\r\n{new string('x', 90_000)}")
            : c.Reply("whole", Fresh));
        await using TestServer server = StartCached(backend);
        string broken = await server.ExchangeAsync(Request("/a"));
        Assert.DoesNotContain("whole", broken, StringComparison.Ordinal);
        Assert.Equal("200 MISS whole", await AskAsync(server));
        Assert.Equal("200 HIT whole", await AskAsync(server));
    }

    [Fact]
    public async Task A_client_that_leaves_does_not_stop_the_others()
    {
        await using var backend = new Backend(async c =>
        {
            await Task.Delay(500);
            await c.Reply("shared", Fresh);
        });
        await using TestServer server = StartCached(backend);
        using (Client client = await server.ConnectAsync())
        {
            await client.SendAsync(Request("/a"));
            await TestServer.Eventually(() => backend.Requests.Count == 1, "no request");
        }

        Assert.Equal("200 HIT shared", await AskAsync(server));
        Assert.Single(backend.Requests);
    }

    [Fact]
    public async Task Conditions_of_the_configuration()
    {
        await using var backend = Counting();
        await using TestServer server = StartCached(backend, "proxy_cache_bypass $http_x_new; proxy_no_cache $http_x_secret; proxy_cache_min_uses 2;");
        Assert.Equal("200 MISS body 1", await AskAsync(server));
        Assert.Equal("200 MISS body 2", await AskAsync(server, "X-Secret: 1\r\n"));
        Assert.Equal("200 MISS body 3", await AskAsync(server));
        Assert.Equal("200 HIT body 3", await AskAsync(server));
        Assert.Equal("200 BYPASS body 4", await AskAsync(server, "X-New: 1\r\n"));
        Assert.Equal("200 HIT body 4", await AskAsync(server, "X-New: 0\r\n"));
    }

    [Fact]
    public async Task A_body_is_never_served_from_the_cache()
    {
        await using var backend = Counting();
        await using TestServer server = StartCached(backend);
        Assert.Equal("200 BYPASS body 1", await AskAsync(server, "Content-Length: 1\r\n", body: "x"));
        Assert.Equal("200 MISS body 2", await AskAsync(server));
    }

    [Fact]
    public async Task Ignored_cookies_go_only_to_the_first_client()
    {
        await using var backend = Counting(Fresh + "Set-Cookie: id=1\r\n");
        await using TestServer server = StartCached(backend, "proxy_ignore_headers Set-Cookie;");
        Assert.Contains("Set-Cookie: id=1\r\n", await server.ExchangeAsync(Request("/a")), StringComparison.Ordinal);
        string hit = await server.ExchangeAsync(Request("/a"));
        Assert.Equal("HIT", Cache(hit));
        Assert.DoesNotContain("Set-Cookie", hit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Works_with_error_pages()
    {
        await using var backend = Counting(Fresh, "404 Not Found");
        await using TestServer server = StartCached(backend, "proxy_intercept_errors on; error_page 404 /missing; location = /missing { return 200 \"own page\"; }");
        Assert.EndsWith("own page", await server.ExchangeAsync(Request("/a")), StringComparison.Ordinal);
        Assert.EndsWith("own page", await server.ExchangeAsync(Request("/a")), StringComparison.Ordinal);
        Assert.Single(backend.Requests);
    }
}
