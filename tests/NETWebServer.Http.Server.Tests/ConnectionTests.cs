using System.Text;
using System.Text.RegularExpressions;

namespace NETWebServer.Http.Server.Tests;

public class ConnectionTests
{
    private const string Hello = "GET /hello HTTP/1.1\r\nHost: a\r\n\r\n";
    private const string HelloClose = "GET /hello HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n";

    private static int Responses(string text) => Regex.Count(text, @"HTTP/1\.1 [2-5]\d\d ");

    [Fact]
    public async Task Serves_several_requests_on_one_connection()
    {
        await using var server = new TestServer();
        using Client client = await server.ConnectAsync();
        for (int i = 0; i < 5; i++)
        {
            await client.SendAsync(Hello);
            string response = await client.ReadUntilAsync("Hello, World!");
            Assert.StartsWith("HTTP/1.1 200 OK\r\nServer: NETWebServer\r\nDate: ", response, StringComparison.Ordinal);
            Assert.Contains("\r\nContent-Length: 13\r\n", response, StringComparison.Ordinal);
            Assert.DoesNotContain("Connection:", response, StringComparison.Ordinal);
        }

        await client.SendAsync(HelloClose);
        Assert.Contains("\r\nConnection: close\r\n", await client.ReadToEndAsync(), StringComparison.Ordinal);
        await TestServer.Eventually(() => server.AccessLog.Contains("GET /hello HTTP/1.1|200|13|6|.", StringComparison.Ordinal), server.AccessLog);
    }

    [Fact]
    public async Task Answers_pipelined_requests_in_order()
    {
        await using var server = new TestServer();
        string bodies = "POST /echo HTTP/1.1\r\nHost: a\r\nContent-Length: 3\r\n\r\nabc"
            + "POST /echo HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\n\r\n2\r\nde\r\n1\r\nf\r\n0\r\n\r\n";
        string response = await server.ExchangeAsync(string.Concat(Enumerable.Repeat(Hello + bodies, 50)) + HelloClose);
        Assert.Equal(151, Responses(response));
        Assert.Equal(50, Regex.Count(response, "\r\n\r\nabcHTTP/1.1 200"));
        Assert.Equal(50, Regex.Count(response, "\r\n\r\ndefHTTP/1.1 200"));
    }

    [Fact]
    public async Task Gives_the_same_answer_for_every_split()
    {
        await using var server = new TestServer();
        string request = "\r\nPOST /echo HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\n\r\n4;x\r\nbody\r\n0\r\nT: v\r\n\r\n" + HelloClose;
        await Parallel.ForAsync(1, request.Length, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (split, _) =>
        {
            using Client client = await server.ConnectAsync();
            await client.SendAsync(request[..split]);
            await Task.Delay(5, CancellationToken.None);
            await client.SendAsync(request[split..]);
            string response = await client.ReadToEndAsync();
            Assert.Contains("\r\n\r\nbodyHTTP/1.1 200", response, StringComparison.Ordinal);
            Assert.EndsWith("Hello, World!", response, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData("GET /hello HTTP/1.0\r\n\r\n", "200 OK", "Connection: close")]
    [InlineData("HEAD /hello HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n", "200 OK", "Content-Length: 13")]
    [InlineData("GET /none HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n", "404 Not Found", "text/html")]
    [InlineData("GET http://a/hello HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n", "200 OK", "Hello")]
    [InlineData("GET /x/../%68ello HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n", "200 OK", "Hello")]
    [InlineData("GET /../x HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n", "400 Bad Request", "")]
    [InlineData("OPTIONS * HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n", "405 ", "")]
    [InlineData("CONNECT a:1 HTTP/1.1\r\nHost: a:1\r\nConnection: close\r\n\r\n", "405 ", "")]
    [InlineData("GET /throw HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n", "503 ", "")]
    [InlineData("GET /bigheader HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n", "200 OK", "\r\n\r\nok")]
    public async Task Answers(string request, string status, string contains)
    {
        await using var server = new TestServer();
        string response = await server.ExchangeAsync(request);
        Assert.StartsWith($"HTTP/1.1 {status}", response, StringComparison.Ordinal);
        Assert.Contains(contains, response, StringComparison.Ordinal);
        Assert.Equal(1, Responses(response));
        Assert.Equal(request.StartsWith("HEAD", StringComparison.Ordinal), response.EndsWith("\r\n\r\n", StringComparison.Ordinal));
    }

    /// <summary>After any framing error the rest of the connection must never be read as a request.</summary>
    [Theory]
    [InlineData("POST /echo HTTP/1.1\r\nHost: a\r\nContent-Length: 5\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n", 400)]
    [InlineData("POST /echo HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: gzip\r\n\r\n", 501)]
    [InlineData("POST /echo HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\n\r\n1;\nx", 400)]
    [InlineData("POST /hello HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\n\r\nzz\r\n", 200)]
    [InlineData("GET /hello HTTP/9.1\r\n", 505)]
    [InlineData("GET https://a/hello HTTP/1.1\r\nHost: a\r\n\r\n", 400)]
    public async Task Closes_after_a_framing_error(string bad, int status)
    {
        await using var server = new TestServer();
        string response = await server.ExchangeAsync(bad + Hello + HelloClose);
        Assert.StartsWith($"HTTP/1.1 {status} ", response, StringComparison.Ordinal);
        Assert.Equal(1, Responses(response));
        Assert.DoesNotContain("<reset>", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refuses_a_duplicate_host()
    {
        await LocalTraffic.RequireUnalteredAsync();
        await Closes_after_a_framing_error("GET /hello HTTP/1.1\r\nHost: a\r\nHost: b\r\n\r\n", 400);
    }

    [Fact]
    public async Task Streams_with_chunks_or_until_close()
    {
        await LocalTraffic.RequireUnalteredAsync();
        await using var server = new TestServer();
        string chunked = await server.ExchangeAsync("GET /stream HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
        Assert.Contains("\r\nTransfer-Encoding: chunked\r\n", chunked, StringComparison.Ordinal);
        Assert.EndsWith($"\r\n\r\n3\r\none\r\n3\r\ntwo\r\n2710\r\n{new string('x', 10_000)}\r\n0\r\n\r\n", chunked, StringComparison.Ordinal);
        string old = await server.ExchangeAsync("GET /stream HTTP/1.0\r\nConnection: keep-alive\r\n\r\n");
        Assert.DoesNotContain("chunked", old, StringComparison.Ordinal);
        Assert.EndsWith("\r\n\r\nonetwo" + new string('x', 10_000), old, StringComparison.Ordinal);
        string head = await server.ExchangeAsync("HEAD /stream HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
        Assert.EndsWith("\r\n\r\n", head, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/short")]
    [InlineData("/throw-late")]
    public async Task A_broken_response_is_cut_off_and_never_looks_complete(string path)
    {
        await using var server = new TestServer();
        string response = await server.ExchangeAsync($"GET {path} HTTP/1.1\r\nHost: a\r\n\r\n");
        Assert.DoesNotContain("\r\n0\r\n\r\n", response, StringComparison.Ordinal);
        Assert.EndsWith("<reset>", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sends_large_responses_to_slow_readers()
    {
        await using var server = new TestServer();
        using Client client = await server.ConnectAsync();
        await client.SendAsync("GET /large HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
        await Task.Delay(300);
        string response = await client.ReadToEndAsync();
        string body = response[(response.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];
        Assert.Equal(3_000_000, body.Length);
        Assert.True(body.Select((c, i) => c == 'a' + i % 26).All(ok => ok));
    }

    [Fact]
    public async Task Reads_bodies_of_every_kind()
    {
        await using var server = new TestServer("client_max_body_size 3m;");
        string body = new('b', 2_000_000);
        string known = await server.ExchangeAsync($"POST /count HTTP/1.1\r\nHost: a\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n{body}");
        Assert.EndsWith("\r\n\r\n2000000", known, StringComparison.Ordinal);
        string chunks = string.Concat(Enumerable.Range(1, 500).Select(i => $"{i:x}\r\n{new string('c', i)}\r\n"));
        string chunked = await server.ExchangeAsync($"POST /count HTTP/1.1\r\nHost: a\r\nConnection: close\r\nTransfer-Encoding: chunked\r\n\r\n{chunks}0\r\n\r\n");
        Assert.EndsWith("\r\n\r\n125250", chunked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Limits_the_body()
    {
        await using var server = new TestServer("client_max_body_size 1k;");
        string known = await server.ExchangeAsync($"POST /count HTTP/1.1\r\nHost: a\r\nContent-Length: 500000\r\n\r\n{new string('b', 5000)}");
        Assert.StartsWith("HTTP/1.1 413 ", known, StringComparison.Ordinal);
        Assert.Contains("\r\nConnection: close\r\n", known, StringComparison.Ordinal);
        string chunked = await server.ExchangeAsync($"POST /count HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\n\r\n800\r\n{new string('b', 0x800)}\r\n0\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 413 ", chunked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Skips_small_unread_bodies_and_keeps_the_connection()
    {
        await using var server = new TestServer();
        string response = await server.ExchangeAsync($"POST /hello HTTP/1.1\r\nHost: a\r\nContent-Length: 20000\r\n\r\n{new string('b', 20000)}{HelloClose}");
        Assert.Equal(2, Regex.Count(response, "Hello, World!"));
    }

    [Fact]
    public async Task Handles_expect_continue()
    {
        await using var server = new TestServer();
        using Client client = await server.ConnectAsync();
        await client.SendAsync("POST /echo HTTP/1.1\r\nHost: a\r\nContent-Length: 2\r\nExpect: 100-continue\r\n\r\n");
        Assert.Equal("HTTP/1.1 100 Continue\r\n\r\n", await client.ReadUntilAsync("\r\n\r\n"));
        await client.SendAsync("hi");
        Assert.StartsWith("HTTP/1.1 200", await client.ReadUntilAsync("\r\n\r\nhi"), StringComparison.Ordinal);

        // Nobody reads this body, so the client is told to go away instead of being asked for it.
        await client.SendAsync("POST /hello HTTP/1.1\r\nHost: a\r\nContent-Length: 2\r\nExpect: 100-continue\r\n\r\n");
        string refused = await client.ReadToEndAsync();
        Assert.DoesNotContain("100 Continue", refused, StringComparison.Ordinal);
        Assert.Contains("Connection: close", refused, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Enforces_head_limits()
    {
        await using var server = new TestServer("large_client_header_buffers 1 16k; max_headers 5;");
        string fits = await server.ExchangeAsync($"GET /hello HTTP/1.1\r\nHost: a\r\nConnection: close\r\nX: {new string('x', 12_000)}\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200", fits, StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 431", await server.ExchangeAsync($"GET /hello HTTP/1.1\r\nHost: a\r\nX: {new string('x', 20_000)}\r\n\r\n"), StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 414", await server.ExchangeAsync($"GET /{new string('x', 20_000)}"), StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 431", await server.ExchangeAsync($"GET /hello HTTP/1.1\r\nHost: a\r\n{string.Concat(Enumerable.Repeat("a: b\r\n", 5))}\r\n"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stops_after_the_configured_number_of_requests()
    {
        await using var server = new TestServer("keepalive_requests 3;");
        Assert.Equal(3, Responses(await server.ExchangeAsync(string.Concat(Enumerable.Repeat(Hello, 10)))));
    }

    [Fact]
    public async Task Times_out_waiting_slow_heads_and_slow_bodies()
    {
        await using var server = new TestServer("client_body_timeout 300ms;", "client_header_timeout 300ms; keepalive_timeout 300ms;".Replace("keepalive_timeout 300ms;", "", StringComparison.Ordinal));
        using Client silent = await server.ConnectAsync();
        Assert.Equal("", await silent.ReadToEndAsync());

        // One byte at a time must not extend the time for the head.
        using Client slow = await server.ConnectAsync();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Task<string> end = slow.ReadToEndAsync();
        foreach (char c in "GET /hello HTTP/1.1\r\nHost: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")
        {
            if (end.IsCompleted)
            {
                break;
            }

            try
            {
                await slow.SendAsync(c.ToString());
            }
            catch (System.Net.Sockets.SocketException)
            {
                break;
            }

            await Task.Delay(50);
        }

        await end;
        Assert.InRange(clock.ElapsedMilliseconds, 250, 1500);
        await TestServer.Eventually(() => server.AccessLog.Contains("-|408|0", StringComparison.Ordinal) || server.AccessLog.Contains("|408|", StringComparison.Ordinal), server.AccessLog);

        string body = await server.ExchangeAsync("POST /echo HTTP/1.1\r\nHost: a\r\nContent-Length: 5\r\n\r\nab");
        Assert.DoesNotContain("200", body, StringComparison.Ordinal);
        await TestServer.Eventually(() => server.ErrorLog.Contains("arrived too slowly", StringComparison.Ordinal), server.ErrorLog);
    }

    [Fact]
    public async Task Times_out_clients_that_do_not_read()
    {
        await using var server = new TestServer("send_timeout 300ms;");
        using Client client = await server.ConnectAsync();
        client.Socket.ReceiveBufferSize = 4096;
        await client.SendAsync("GET /large HTTP/1.1\r\nHost: a\r\n\r\n" + "GET /large HTTP/1.1\r\nHost: a\r\n\r\n");
        await TestServer.Eventually(() => server.Connections.Count == 0, "the connection is still open");
    }

    [Fact]
    public async Task Waiting_connections_hold_no_buffers()
    {
        await using var server = new TestServer();
        var clients = new List<Client>();
        for (int i = 0; i < 50; i++)
        {
            Client client = await server.ConnectAsync();
            clients.Add(client);
            await client.SendAsync(Hello);
            await client.ReadUntilAsync("Hello, World!");
        }

        await TestServer.Eventually(() => server.Buffers.Rented == 0, $"{server.Buffers.Rented} buffers are held");
        Assert.Equal(50, server.Connections.Count);
        Assert.Equal(20, server.Connections.CloseIdle(20));
        await TestServer.Eventually(() => server.Connections.Count == 30, "idle connections were not closed");
        clients.ForEach(c => c.Dispose());
    }

    [Fact]
    public async Task Stopping_finishes_requests_in_progress()
    {
        await using var server = new TestServer();
        using Client idle = await server.ConnectAsync();
        await idle.SendAsync(Hello);
        await idle.ReadUntilAsync("Hello, World!");
        using Client busy = await server.ConnectAsync();
        await busy.SendAsync("GET /slow HTTP/1.1\r\nHost: a\r\n\r\n");
        await Task.Delay(100);
        Task closing = server.Connections.CloseAllAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("", await idle.ReadToEndAsync());
        string response = await busy.ReadToEndAsync();
        Assert.Contains("Connection: close", response, StringComparison.Ordinal);
        Assert.EndsWith("slow", response, StringComparison.Ordinal);
        await closing.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Clients_that_vanish_at_any_point_leave_nothing_behind()
    {
        await using var server = new TestServer();
        string request = "POST /echo HTTP/1.1\r\nHost: a\r\nContent-Length: 40\r\n\r\n0123456789GET /large HTTP/1.1\r\nHost: a\r\n\r\n";
        await Parallel.ForAsync(0, 300, new ParallelOptions { MaxDegreeOfParallelism = 32 }, async (i, _) =>
        {
            using Client client = await server.ConnectAsync();
            await client.SendAsync(request[..(i % request.Length)]);
            if (i % 2 == 0)
            {
                client.Socket.Close(0);
            }
        });
        await TestServer.Eventually(() => server.Connections.Count == 0, "connections are left");
    }

    /// <summary>
    /// A head that fills its buffer moves to a larger one. If the client then stops, its log entry
    /// must not be read from the old buffer, which may hold another client's request by then.
    /// </summary>
    [Fact]
    public async Task An_unfinished_head_never_logs_another_request()
    {
        await LocalTraffic.RequireUnalteredAsync();
        await using var server = new TestServer(httpSettings: "client_header_timeout 500ms; keepalive_requests 1000000;");
        var clients = new List<Client>();
        for (int i = 0; i < 40; i++)
        {
            Client client = await server.ConnectAsync();
            clients.Add(client);
            string head = "GET /" + new string('p', 3900) + " HTTP/1.1\r\nX: ";
            await client.SendAsync(head + new string('x', 4096 - head.Length));
        }

        await Parallel.ForAsync(0, 8, async (_, _) =>
        {
            using Client victim = await server.ConnectAsync();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 1200)
            {
                await victim.SendAsync("GET /hello HTTP/1.1\r\nHost: a\r\nAuthorization: Bearer TOPSECRET\r\n\r\n");
                await victim.ReadUntilAsync("Hello, World!");
            }
        });
        await TestServer.Eventually(() => Regex.Count(server.AccessLog, @"\|408\|0\|") == 40, "the timeouts were not logged");
        Assert.DoesNotContain("TOPSECRET", server.AccessLog, StringComparison.Ordinal);
        Assert.Equal(40, Regex.Count(server.AccessLog, @"GET /p{3900} HTTP/1\.1\|408\|"));
        clients.ForEach(c => c.Dispose());
    }

    [Fact]
    public async Task Long_values_do_not_push_out_the_rest_of_a_log_entry()
    {
        await using var server = new TestServer();
        await server.ExchangeAsync("GET /" + new string('"', 20_000) + " HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
        await TestServer.Eventually(() => server.AccessLog.Contains("\\x22...|404|", StringComparison.Ordinal), server.AccessLog);
        Assert.InRange(server.AccessLog.Length, 1000, 5000);
    }

    [Fact]
    public async Task Log_entries_cannot_be_forged()
    {
        await using var server = new TestServer();
        await server.ExchangeAsync("GET /\"|200|x\\ HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
        await TestServer.Eventually(() => server.AccessLog.Contains("GET /\\x22|200|x\\x5C HTTP/1.1|404", StringComparison.Ordinal), server.AccessLog);
    }

    [Fact]
    public async Task Random_streams_get_as_many_answers_as_requests()
    {
        // Valid requests with random bodies: the server and this test must agree on every boundary.
        await using var server = new TestServer();
        await Parallel.ForAsync(0, 100, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (seed, _) =>
        {
            var random = new Random(seed);
            var stream = new StringBuilder();
            var expected = new StringBuilder();
            int count = random.Next(1, 30);
            for (int i = 0; i < count; i++)
            {
                string body = string.Concat(Enumerable.Range(0, random.Next(60)).Select(_ => random.Next(8) == 0 ? "\r\n" : ((char)('A' + random.Next(26))).ToString()));
                expected.Append(body);
                stream.Append("POST /echo HTTP/1.1\r\nHost: a\r\n");
                if (random.Next(2) == 0)
                {
                    stream.Append($"Content-Length: {body.Length}\r\n\r\n{body}");
                    continue;
                }

                stream.Append("Transfer-Encoding: chunked\r\n\r\n");
                for (int at = 0; at < body.Length;)
                {
                    int length = random.Next(1, body.Length - at + 1);
                    stream.Append($"{length:X}{(random.Next(3) == 0 ? ";e=\"x\"" : "")}\r\n{body.AsSpan(at, length)}\r\n");
                    at += length;
                }

                stream.Append("0\r\n\r\n");
            }

            string response = await server.ExchangeAsync(stream + HelloClose);
            Assert.Equal(count + 1, Responses(response));
            string bodies = Regex.Replace(response, @"HTTP/1\.1 200 OK\r\n(?:[^\r\n]+\r\n)*\r\n", "");
            Assert.Equal(expected + "Hello, World!", bodies);
        });
    }
}
