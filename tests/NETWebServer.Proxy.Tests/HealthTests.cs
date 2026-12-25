using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using NETWebServer.Http.Features.Tests;
using NETWebServer.Http.Server.Tests;

namespace NETWebServer.Proxy.Tests;

/// <summary>Health checks, sticky sessions, the circuit breaker and retries, with real connections.</summary>
public sealed class HealthTests : ProxyTest
{
    private static TestServer StartGroup(string group, string settings = "", string http = "") =>
        Start($"location / {{ proxy_pass http://app; {settings} }}", $"{http} upstream app {{ {group} }} log_format l \"$status|$upstream_addr|$upstream_sticky_status\"; access_log other.log l;");

    private static Backend Named(string name, Func<bool>? isHealthy = null) => new(c =>
        c.Request.Line.StartsWith("GET /healthz ", StringComparison.Ordinal)
            ? c.Reply(isHealthy?.Invoke() == false ? "state: bad" : "state: good", "X-State: up\r\n", isHealthy?.Invoke() == false ? "500 Broken" : "200 OK")
            : c.Reply(name));

    private static async Task<string> Answers(TestServer server, int count, string headers = "")
    {
        string all = "";
        for (int i = 0; i < count; i++)
        {
            all += Body(await server.ExchangeAsync(Request("/", headers)));
        }

        return all;
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("match=m", "match m { status 200; header X-State = up; header ! X-Other; body ~ \"state: +good\"; }")]
    [InlineData("match=m", "match m { status ! 500-599; }")]
    [InlineData("match=m", "match m { status 200 500; body !~ bad; }")]
    public async Task Leaves_out_a_server_that_fails_its_checks(string parameters, string http)
    {
        bool isHealthy = true;
        await using Backend a = Named("a", () => Volatile.Read(ref isHealthy));
        await using Backend b = Named("b");
        await using TestServer server = StartGroup($"server {a.Address}; server {b.Address}; health_check uri=/healthz interval=1s jitter=0s passes=1 {parameters};", http: http);
        Assert.Equal("abab", await Answers(server, 4));
        Volatile.Write(ref isHealthy, false);
        await TestServer.Eventually(() => server.ErrorLog.Contains("because it failed its health check", StringComparison.Ordinal), server.ErrorLog);
        Assert.Equal("bbbb", await Answers(server, 4));
        Volatile.Write(ref isHealthy, true);
        await TestServer.Eventually(() => server.ErrorLog.Contains("has passed its health check", StringComparison.Ordinal), server.ErrorLog);
        Assert.Contains("a", await Answers(server, 4), StringComparison.Ordinal);
        Received check = a.Requests.First(r => r.Line == "GET /healthz HTTP/1.1");
        Assert.Equal("127.0.0.1", check.Header("Host"));
    }

    [Fact]
    public async Task A_mandatory_check_comes_before_the_first_request()
    {
        var gate = new TaskCompletionSource();
        await using var backend = new Backend(async c =>
        {
            if (c.Request.Line.Contains("healthz", StringComparison.Ordinal))
            {
                await gate.Task;
            }

            await c.Reply("x");
        });
        await using TestServer server = StartGroup($"server {backend.Address}; health_check uri=/healthz mandatory;");
        Assert.Equal("502", Status(await server.ExchangeAsync(Get)));
        gate.SetResult();
        await TestServer.Eventually(() => server.ErrorLog.Contains("has passed", StringComparison.Ordinal), server.ErrorLog);
        Assert.Equal("x", await Answers(server, 1));
    }

    [Fact]
    public async Task Checks_can_use_tls_or_only_connect()
    {
        using var certificates = new Certificates();
        using X509Certificate2 authority = Certificates.Authority("Test CA");
        using X509Certificate2 issued = Certificates.Issue(authority, "app.test");
        using X509Certificate2 own = Certificates.Usable(issued);
        string file = Path.Combine(certificates.Root, "ca.pem").Replace('\\', '/');
        await File.WriteAllTextAsync(file, authority.ExportCertificatePem(), TestContext.Current.CancellationToken);
        await using var secure = new Backend(certificate: own);
        int dead = Backend.DeadPort();
        await using TestServer tls = Start("", $"proxy_ssl_trusted_certificate {file}; upstream app {{ server {secure.Address}; health_check type=https host=app.test mandatory; }} server {{ listen 127.0.0.1:0; location / {{ proxy_pass http://app; }} }}");
        await TestServer.Eventually(() => tls.ErrorLog.Contains("has passed", StringComparison.Ordinal), tls.ErrorLog);
        await using TestServer wrong = Start("", $"proxy_ssl_trusted_certificate {file}; upstream app {{ server {secure.Address}; health_check type=https host=other.test; }} server {{ listen 127.0.0.1:0; location / {{ proxy_pass http://app; }} }}");
        await TestServer.Eventually(() => wrong.ErrorLog.Contains("the TLS handshake failed", StringComparison.Ordinal), wrong.ErrorLog);
        await using TestServer tcp = StartGroup($"server 127.0.0.1:{dead}; server {secure.Address}; health_check type=tcp;");
        await TestServer.Eventually(() => tcp.ErrorLog.Contains($"{dead} in \"app\" is not used", StringComparison.Ordinal), tcp.ErrorLog);
    }

    [Fact]
    public async Task A_cookie_brings_the_client_back()
    {
        await using Backend a = Named("a");
        await using Backend b = Named("b");
        await using TestServer server = StartGroup($"server {a.Address}; server {b.Address}; sticky cookie route;");
        string response = await server.ExchangeAsync(Get);
        Match cookie = Regex.Match(response, "Set-Cookie: (route=[A-Za-z0-9_-]{22}); Path=/; HttpOnly; SameSite=Lax\r\n");
        Assert.True(cookie.Success, response);
        string own = Body(response);
        string same = await server.ExchangeAsync(Request("/", $"Cookie: x=1; {cookie.Groups[1].Value}; y=2\r\n"));
        Assert.DoesNotContain("Set-Cookie", same, StringComparison.Ordinal);
        Assert.Equal(new string(own[0], 5), await Answers(server, 5, $"Cookie: {cookie.Groups[1].Value}\r\n"));

        // When its server fails, the client gets another one and a new cookie.
        await (own == "a" ? a : b).DisposeAsync();
        string moved = await server.ExchangeAsync(Request("/", $"Cookie: {cookie.Groups[1].Value}\r\n"));
        Assert.Equal(own == "a" ? "b" : "a", Body(moved));
        Assert.Contains("Set-Cookie: route=", moved, StringComparison.Ordinal);
        await TestServer.Eventually(() => server.AccessLog.Contains("|NEW", StringComparison.Ordinal) && server.AccessLog.Contains("|HIT", StringComparison.Ordinal) && server.AccessLog.Contains("|MISS", StringComparison.Ordinal), server.AccessLog);
    }

    [Fact]
    public async Task Cookie_attributes_follow_the_configuration()
    {
        await using var backend = new Backend();
        await using TestServer server = StartGroup($"server {backend.Address}; sticky cookie id expires=1h path=/app domain=.shop.example samesite=none;");
        string response = await server.ExchangeAsync(Get);
        Assert.Matches("Set-Cookie: id=[^;]{22}; Expires=[A-Z][a-z]{2}, [^;]* GMT; Max-Age=3600; Domain=\\.shop\\.example; Path=/app; HttpOnly; SameSite=None; Secure\r\n", response);
    }

    [Fact]
    public async Task The_breaker_takes_out_a_server_that_answers_with_errors()
    {
        await using var a = new Backend(c => c.Reply("a", status: "500 Broken"));
        await using Backend b = Named("b");
        await using TestServer server = StartGroup($"server {a.Address}; server {b.Address}; circuit_breaker requests=5 time=1m;");
        Assert.Equal("ababababab" + "bbbbb", await Answers(server, 15));
        await TestServer.Eventually(() => server.ErrorLog.Contains("has failed 5 of 5 requests and is not used for 60 s", StringComparison.Ordinal), server.ErrorLog);
    }

    [Fact]
    public async Task Retries_stop_when_the_budget_is_used_up()
    {
        await using var a = new Backend(c => c.Reply("a", status: "503 Busy"));
        await using var b = new Backend(c => c.Reply("b", status: "503 Busy"));
        await using TestServer server = StartGroup($"server {a.Address} max_fails=0; server {b.Address} max_fails=0; retry_budget 10% min=2;", "proxy_next_upstream http_503;");
        for (int i = 0; i < 20; i++)
        {
            Assert.Equal("503", Status(await server.ExchangeAsync(Get)));
        }

        Assert.InRange(a.Requests.Count + b.Requests.Count, 22, 25);
        await TestServer.Eventually(() => server.ErrorLog.Contains("retry_budget", StringComparison.Ordinal), server.ErrorLog);
    }

    [Fact]
    public async Task Keys_and_addresses_choose_the_same_server()
    {
        await using Backend a = Named("a");
        await using Backend b = Named("b");
        await using Backend c = Named("c");
        string servers = $"server {a.Address}; server {b.Address}; server {c.Address};";
        await using TestServer hash = StartGroup(servers + " hash $arg_id consistent;");
        var found = new HashSet<string>();
        for (int id = 0; id < 20; id++)
        {
            string first = Body(await hash.ExchangeAsync(Request($"/?id={id}")));
            Assert.Equal(first, Body(await hash.ExchangeAsync(Request($"/other?id={id}"))));
            found.Add(first);
        }

        Assert.Equal(3, found.Count);
        await using TestServer address = StartGroup(servers + " ip_hash;", http: "set_real_ip_from 127.0.0.1; real_ip_header X-Forwarded-For;");
        Assert.Equal(3, (await Task.WhenAll(Enumerable.Range(1, 30).Select(async i => Body(await address.ExchangeAsync(Request("/", $"X-Forwarded-For: 10.0.{i}.1\r\n")))))).Distinct().Count());
        Assert.Single((await Answers(address, 5, "X-Forwarded-For: 10.0.7.1\r\n") + await Answers(address, 5, "X-Forwarded-For: 10.0.7.200\r\n")).Distinct());
    }

    [Fact]
    public async Task Killing_a_server_under_load_fails_no_request()
    {
        Backend[] backends = [Named("a"), Named("b"), Named("c")];
        await using TestServer server = StartGroup(string.Concat(backends.Select(b => $"server {b.Address};")));
        int count = 0;
        var problems = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var stop = new CancellationTokenSource();
        Task[] clients = [.. Enumerable.Range(0, 32).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                string response = await server.ExchangeAsync(Get);
                Interlocked.Increment(ref count);
                if (Status(response) != "200")
                {
                    problems.Enqueue(response);
                }
            }
        }))];
        await TestServer.Eventually(() => Volatile.Read(ref count) > 300, "requests are answered");
        await backends[1].DisposeAsync();
        int before = Volatile.Read(ref count);
        await TestServer.Eventually(() => Volatile.Read(ref count) > before + 1000, "requests are answered");
        await stop.CancelAsync();
        await Task.WhenAll(clients);
        Assert.Empty(problems);
        await backends[0].DisposeAsync();
        await backends[2].DisposeAsync();
    }
}
