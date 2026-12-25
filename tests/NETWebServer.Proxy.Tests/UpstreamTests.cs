using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using NETWebServer.Http.Server.Tests;

namespace NETWebServer.Proxy.Tests;

/// <summary>Choosing servers, keeping connections, and what happens when something fails.</summary>
public sealed class UpstreamTests : ProxyTest
{
    private static TestServer StartGroup(string servers, string settings = "") =>
        Start($"location / {{ proxy_pass http://app; {settings} }}", $"upstream app {{ {servers} }} log_format l \"$status|$upstream_addr|$upstream_status|$upstream_response_length|$upstream_http_x_name\"; access_log other.log l;");

    private static async Task<string> Answers(TestServer server, int count)
    {
        var all = new List<string>();
        for (int i = 0; i < count; i++)
        {
            all.Add(Body(await server.ExchangeAsync(Get)));
        }

        return string.Concat(all);
    }

    [Fact]
    public async Task Spreads_requests_by_weight()
    {
        await using var a = new Backend(c => c.Reply("a"));
        await using var b = new Backend(c => c.Reply("b"));
        await using var c = new Backend(x => x.Reply("c"));
        await using TestServer server = StartGroup($"server {a.Address} weight=5; server {b.Address}; server {c.Address}; server 127.0.0.1:1 down; server 127.0.0.1:1 backup;");
        Assert.Equal("aabacaa", await Answers(server, 7));
    }

    [Fact]
    public async Task Uses_connections_again()
    {
        await using var backend = new Backend(c => c.Reply("x", "X-Name: n\r\n"));
        await using TestServer server = StartGroup($"server {backend.Address}; keepalive_requests 3;");
        await Answers(server, 6);
        Assert.Equal([1, 1, 1, 2, 2, 2], backend.Requests.Select(r => r.Connection));
        await TestServer.Eventually(() => server.AccessLog.Contains($"200|{backend.Address}|200|1|n\n", StringComparison.Ordinal), server.AccessLog);
    }

    [Theory]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 1\r\nConnection: close\r\n\r\nx")]
    [InlineData("HTTP/1.0 200 OK\r\nContent-Length: 1\r\n\r\nx")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 1\r\n\r\nxHTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\npoison")]
    public async Task Does_not_use_a_doubtful_connection_again(string raw)
    {
        await using var backend = new Backend(c => c.Send(raw));
        await using TestServer server = Start(backend);
        Assert.Equal("xxx", await Answers(server, 3));
        Assert.Equal(3, backend.Connections);
    }

    [Fact]
    public async Task An_answer_to_nobody_reaches_nobody()
    {
        // The extra response arrives while the connection is idle.
        await using var backend = new Backend(async c =>
        {
            await c.Reply("x");
            await Task.Delay(100);
            await c.Reply("poison");
        });
        await using TestServer server = Start(backend);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal("x", await Answers(server, 1));
            await Task.Delay(300);
        }

        Assert.Equal(3, backend.Connections);
    }

    [Theory]
    [InlineData("GET", "")]
    [InlineData("POST", "Content-Length: 2\r\n")]
    public async Task A_closed_idle_connection_is_not_an_error(string method, string headers)
    {
        // The server closes each connection after one answer without saying so.
        await using var backend = new Backend(async c =>
        {
            await c.Reply("x");
            c.Keep = false;
        });
        await using TestServer server = Start(backend);
        for (int i = 0; i < 20; i++)
        {
            await Task.Delay(i % 3 * 10);
            Assert.Equal("200", Status(await server.ExchangeAsync(Request("/", headers, method, headers.Length > 0 ? "xy" : ""))));
        }

        Assert.Equal(20, backend.Requests.Count);
    }

    [Fact]
    public async Task Goes_to_the_next_server_when_one_is_down()
    {
        await using var backend = new Backend(c => c.Reply("b"));
        int dead = Backend.DeadPort();
        await using TestServer server = StartGroup($"server 127.0.0.1:{dead}; server {backend.Address};");

        // Nothing was sent to the first server, so a POST may go on as well.
        Assert.Equal("b", Body(await server.ExchangeAsync(Request("/", "Content-Length: 2\r\n", "POST", "xy"))));
        Assert.Equal("xy", backend.Last.Body);
        await TestServer.Eventually(() => server.AccessLog.Contains($"200|127.0.0.1:{dead}, {backend.Address}|502, 200|0, 1|", StringComparison.Ordinal), server.AccessLog);
        await TestServer.Eventually(() => server.ErrorLog.Contains("is not used for 10 s", StringComparison.Ordinal), server.ErrorLog);
        await Answers(server, 5);
        Assert.Single(server.ErrorLog.Split('\n'), l => l.Contains("cannot connect", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("GET", "", 2, "ok")]
    [InlineData("POST", "", 1, null)]
    [InlineData("POST", "proxy_next_upstream error non_idempotent;", 2, "ok")]
    [InlineData("GET", "proxy_next_upstream off;", 1, null)]
    [InlineData("GET", "proxy_next_upstream_tries 1;", 1, null)]
    public async Task Sends_a_request_again_only_if_that_is_safe(string method, string settings, int requests, string? body)
    {
        int count = 0;
        Task Handle(Call c) => Interlocked.Increment(ref count) == 1 ? c.Raw("") : c.Reply("ok");
        await using var a = new Backend(Handle);
        await using var b = new Backend(Handle);
        await using TestServer server = StartGroup($"server {a.Address}; server {b.Address};", settings);
        string response = await server.ExchangeAsync(Request("/", method == "POST" ? "Content-Length: 2\r\n" : "", method, method == "POST" ? "xy" : ""));
        Assert.Equal(requests, a.Requests.Count + b.Requests.Count);
        Assert.Equal(body is null ? "502" : "200", Status(response));
    }

    [Fact]
    public async Task Never_sends_a_request_again_after_the_answer_has_begun()
    {
        await using var a = new Backend(c => c.Raw("HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\npart"));
        await using var b = new Backend(c => c.Reply("other"));
        await using TestServer server = StartGroup($"server {a.Address}; server {b.Address} backup;");
        Assert.DoesNotContain("other", await server.ExchangeAsync(Get), StringComparison.Ordinal);
        Assert.Empty(b.Requests);
    }

    [Fact]
    public async Task Goes_on_after_chosen_statuses()
    {
        await using var a = new Backend(c => c.Reply("a", status: "503 Busy"));
        await using var b = new Backend(c => c.Reply("b"));
        await using TestServer server = StartGroup($"server {a.Address}; server {b.Address};", "proxy_next_upstream http_503;");
        Assert.Equal("bb", await Answers(server, 2));

        // When no other server is left, the answer is better than a page of our own.
        await using TestServer alone = StartGroup($"server {a.Address};", "proxy_next_upstream http_503;");
        Assert.Equal("a", await Answers(alone, 1));
    }

    [Fact]
    public async Task Stops_waiting_for_a_silent_server()
    {
        await using var silent = new Backend(async c => _ = await c.Stream.ReadAsync(new byte[1]));
        await using TestServer server = Start(silent, "proxy_read_timeout 300ms;");
        var clock = Stopwatch.StartNew();
        Assert.Equal("504", Status(await server.ExchangeAsync(Get)));
        Assert.InRange(clock.ElapsedMilliseconds, 250, 3000);
        await TestServer.Eventually(() => silent.Open == 0, "the connection is closed");
    }

    [Fact]
    public async Task Limits_requests_and_lets_a_few_wait()
    {
        int active = 0;
        int most = 0;
        await using var backend = new Backend(async c =>
        {
            int now = Interlocked.Increment(ref active);
            most = Math.Max(most, now);
            await Task.Delay(150);
            Interlocked.Decrement(ref active);
            await c.Reply("x");
        });
        await using TestServer server = StartGroup($"server {backend.Address} max_conns=2; queue 4 timeout=5s;");
        string[] responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => server.ExchangeAsync(Get)));
        Assert.Equal(2, most);
        Assert.Equal(6, responses.Count(r => Status(r) == "200"));
        Assert.Equal(4, responses.Count(r => Status(r) == "502"));
    }

    [Fact]
    public async Task Gives_up_waiting_in_the_queue()
    {
        await using var backend = new Backend(async c =>
        {
            await Task.Delay(1500);
            await c.Reply("x");
        });
        await using TestServer server = StartGroup($"server {backend.Address} max_conns=1; queue 5 timeout=200ms;");
        Task<string> first = server.ExchangeAsync(Get);
        await TestServer.Eventually(() => backend.Requests.Count == 1, "the first is being answered");
        Assert.Equal("502", Status(await server.ExchangeAsync(Get)));
        Assert.Equal("200", Status(await first));
    }

    [Fact]
    public async Task Works_over_a_local_socket()
    {
        string path = Path.Combine(Path.GetTempPath(), $"nws-{Guid.NewGuid():N}.sock");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen();
        Task<string> app = Task.Run(async () =>
        {
            using Socket socket = await listener.AcceptAsync();
            byte[] buffer = new byte[4096];
            int count = await socket.ReceiveAsync(buffer);
            await socket.SendAsync("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nlocal"u8.ToArray());
            return System.Text.Encoding.ASCII.GetString(buffer, 0, count);
        });
        await using (TestServer server = Start($"location / {{ proxy_pass \"http://unix:{path.Replace('\\', '/')}:/base/\"; }}"))
        {
            Assert.Equal("local", Body(await server.ExchangeAsync(Request("/x"))));
            Assert.StartsWith("GET /base/x HTTP/1.1\r\nHost: localhost\r\n", await app, StringComparison.Ordinal);
        }

        File.Delete(path);
    }

    [Fact]
    public async Task Follows_changes_in_dns()
    {
        await using var backend = new Backend(c => c.Reply("found"));
        using var dns = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        byte last = 2;
        var asked = new List<ushort>();
        Task serving = Task.Run(async () =>
        {
            while (true)
            {
                UdpReceiveResult query;
                try
                {
                    query = await dns.ReceiveAsync();
                }
                catch (Exception e) when (e is ObjectDisposedException or SocketException)
                {
                    return;
                }

                lock (asked)
                {
                    asked.Add(BinaryPrimitives.ReadUInt16BigEndian(query.Buffer));
                }

                bool isV4 = query.Buffer[^3] == 1;
                byte[] answer = [.. query.Buffer, .. isV4 ? (byte[])[0xC0, 12, 0, 1, 0, 1, 0, 0, 0, 1, 0, 4, 127, 0, 0, last] : []];
                answer[2] = 0x81;
                answer[7] = isV4 ? (byte)1 : (byte)0;

                // An answer with a wrong ID, as somebody who guesses would send it, comes first.
                byte[] forged = [.. answer];
                forged[0] ^= 1;
                forged[^1] = 99;
                await dns.SendAsync(forged, query.RemoteEndPoint);
                await dns.SendAsync(answer, query.RemoteEndPoint);
            }
        });
        int port = ((IPEndPoint)dns.Client.LocalEndPoint!).Port;
        await using (TestServer server = Start("location / { proxy_pass http://app; proxy_connect_timeout 500ms; }", $"resolver 127.0.0.1:{port}; upstream app {{ server app.example:{backend.Port} resolve; }}"))
        {
            // Nothing listens at 127.0.0.2 for this port, or the wrong address was used.
            Assert.Contains(Status(await server.ExchangeAsync(Get)), (string[])["502", "504"]);
            last = 1;
            await TestServer.Eventually(() =>
            {
                Task.Delay(100).Wait();
                return Body(server.ExchangeAsync(Get).Result) == "found";
            }, "the new address is used");
            Assert.DoesNotContain("127.0.0.99", server.ErrorLog, StringComparison.Ordinal);
        }

        dns.Dispose();
        await serving;
        Assert.True(asked.Distinct().Count() > asked.Count / 2, "the IDs are random");
    }

    [Fact]
    public async Task Uses_addresses_from_variables()
    {
        await using var a = new Backend(c => c.Reply("a"));
        await using var b = new Backend(c => c.Reply("b"));
        await using TestServer server = Start(
            "location / { proxy_pass http://$backend; }",
            $"upstream group {{ server {b.Address}; }} map $arg_to $backend {{ a {a.Address}; b group; default \"bad address\"; }}");
        Assert.Equal("a", Body(await server.ExchangeAsync(Request("/?to=a"))));
        Assert.Equal("b", Body(await server.ExchangeAsync(Request("/?to=b"))));
        Assert.Equal("500", Status(await server.ExchangeAsync(Request("/?to=c"))));
    }

    /// <summary>Many clients and servers that fail at random. Every answer must belong to its request.</summary>
    [Fact]
    public async Task Never_mixes_up_requests()
    {
        Backend Unreliable(int seed)
        {
            var random = new Random(seed);
            return new Backend(async c =>
            {
                int choice;
                lock (random)
                {
                    choice = random.Next(12);
                }

                string body = $"[{c.Request.Line}|{c.Request.Body}]";
                switch (choice)
                {
                    case 0:
                        await c.Raw("");
                        break;
                    case 1:
                        await c.Raw($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length + 9}\r\n\r\n{body}");
                        break;
                    case 2:
                        await c.Reply(body);
                        c.Keep = false;
                        break;
                    case 3:
                        await c.Send($"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n{body.Length:x}\r\n{body}\r\n0\r\n\r\n");
                        break;
                    case 4:
                        // Together, because nothing can tell a late one from the answer to the next request.
                        await c.Send($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\n\r\n{body}HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\npoison");
                        break;
                    default:
                        await c.Reply(body);
                        break;
                }
            });
        }

        await using Backend a = Unreliable(1);
        await using Backend b = Unreliable(2);
        await using TestServer server = StartGroup($"server {a.Address} max_fails=0; server {b.Address} max_fails=0; keepalive 4;");
        int good = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, 32), async (worker, _) =>
        {
            for (int i = 0; i < 60; i++)
            {
                string id = $"{worker}-{i}";
                bool post = i % 3 == 0;
                string response = await server.ExchangeAsync(post ? Request($"/{id}", $"Content-Length: {id.Length}\r\n", "POST", id) : Request($"/{id}"));
                Assert.DoesNotContain("poison", response, StringComparison.Ordinal);
                if (response.Contains('['))
                {
                    Assert.Contains($"[{(post ? "POST" : "GET")} /{id} HTTP/1.1|{(post ? id : "")}]", response, StringComparison.Ordinal);
                    Interlocked.Increment(ref good);
                }
                else
                {
                    // Broken off before the first byte of the body, or no answer at all.
                    Assert.True(Status(response) == "502" || response.EndsWith("\r\n\r\n", StringComparison.Ordinal) || response.EndsWith("<reset>", StringComparison.Ordinal), response);
                }
            }
        });
        Assert.InRange(good, 1500, 1920);
    }
}
