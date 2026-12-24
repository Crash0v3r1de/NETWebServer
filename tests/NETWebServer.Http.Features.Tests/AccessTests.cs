using System.Diagnostics;
using NETWebServer.Http.Access;
using NETWebServer.Http.Server.Tests;

namespace NETWebServer.Http.Features.Tests;

public class AccessTests
{
    private static TestServer Start(string settings, string http = "") => new(settings, http, extra: [new AccessFeature(), new CheckedFeature()]);

    private static Task<string> Get(TestServer server, string target = "/checked", string headers = "") =>
        server.ExchangeAsync($"GET {target} HTTP/1.1\r\nHost: h\r\nConnection: close\r\n{headers}\r\n");

    private static string StatusOf(string response) => response[9..12];

    [Theory]
    [InlineData("deny all;", "403")]
    [InlineData("allow 127.0.0.1; deny all;", "200")]
    [InlineData("deny 127.0.0.0/8; allow all;", "403")]
    [InlineData("allow 10.0.0.0/8; deny ::/0;", "200")]
    [InlineData("deny all; location /checked { allow all; }", "200")]
    [InlineData("deny all; location /checked { }", "403")]
    public async Task Address_rules_decide_in_order(string settings, string expected)
    {
        await using TestServer server = Start(settings);
        Assert.Equal(expected, StatusOf(await Get(server)));
    }

    [Fact]
    public async Task Requests_over_the_rate_are_refused_and_logged()
    {
        await using TestServer server = Start(
            "limit_req zone=one burst=2 nodelay; limit_req_status 429; add_header X-Limit $limit_req_status always;",
            "limit_req_zone $binary_remote_addr zone=one:32k rate=1r/m;");
        var found = new List<string>();
        for (int i = 0; i < 5; i++)
        {
            found.Add(StatusOf(await Get(server)));
        }

        Assert.Equal(["200", "200", "200", "429", "429"], found);
        Assert.Contains("X-Limit: REJECTED\r\n", await Get(server), StringComparison.Ordinal);
        await TestServer.Eventually(() => server.ErrorLog.Contains("over the request rate of zone \"one\"", StringComparison.Ordinal), server.ErrorLog);
    }

    [Fact]
    public async Task A_burst_is_slowed_down()
    {
        await using TestServer server = Start("limit_req zone=one burst=10;", "limit_req_zone $http_host zone=one:32k rate=10r/s;");
        long start = Stopwatch.GetTimestamp();
        string[] all = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Get(server)));
        Assert.All(all, r => Assert.Equal("200", StatusOf(r)));
        Assert.InRange(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 400, 3000);
    }

    [Fact]
    public async Task A_refused_request_counts_for_no_limit()
    {
        await using TestServer server = Start(
            "limit_req zone=wide burst=1 nodelay; limit_req zone=narrow;",
            "limit_req_zone $http_host zone=wide:32k rate=1r/m; limit_req_zone $arg_k zone=narrow:32k rate=1r/m;");
        Assert.Equal("200", StatusOf(await Get(server, "/checked?k=1")));
        Assert.Equal("503", StatusOf(await Get(server, "/checked?k=1")));
        Assert.Equal("503", StatusOf(await Get(server, "/checked?k=1")));
        Assert.Equal("200", StatusOf(await Get(server, "/checked?k=2")));
        Assert.Equal("503", StatusOf(await Get(server, "/checked?k=3")));
    }

    [Fact]
    public async Task An_empty_key_has_no_limit_and_a_dry_run_only_reports()
    {
        await using TestServer server = Start(
            "limit_req zone=one; location /dry { limit_req_dry_run on; add_header X-Limit $limit_req_status; }",
            "limit_req_zone $arg_k zone=one:32k rate=1r/m;");
        Assert.Equal("200", StatusOf(await Get(server)));
        Assert.Equal("200", StatusOf(await Get(server)));
        Assert.Contains("X-Limit: PASSED", await Get(server, "/dry?k=1"), StringComparison.Ordinal);
        Assert.Contains("X-Limit: REJECTED_DRY_RUN", await Get(server, "/dry?k=1"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Open_requests_are_limited_and_given_back()
    {
        await using TestServer server = Start("limit_conn one 2;", "limit_conn_zone $http_host zone=one:32k;");
        for (int round = 0; round < 3; round++)
        {
            Task<string>[] slow = [Get(server, "/checked?wait=1"), Get(server, "/checked?wait=1")];
            await TestServer.Eventually(() => CheckedFeature.Waiting == 2, "the requests did not start");
            Assert.Equal("503", StatusOf(await Get(server)));
            CheckedFeature.Continue();
            Assert.All(await Task.WhenAll(slow), r => Assert.Equal("200", StatusOf(r)));

            // The place is free once the request has been logged, which is just after the client has its answer.
            await TestServer.Eventually(() => server.Services.Zones.All.All(z => z.Zone.Count == 0), "a place was not given back");
        }
    }

    [Theory]
    [InlineData("add_header A 1; add_header B $arg_v;", "/checked?v=2", "A: 1\r\nB: 2\r\n")]
    [InlineData("add_header A 1; location /checked { add_header B 2; }", "/checked", "B: 2\r\n")]
    [InlineData("add_header A 1; location /checked { add_header_inherit merge; add_header B 2; }", "/checked", "A: 1\r\nB: 2\r\n")]
    [InlineData("add_header A 1; location /checked { add_header_inherit off; }", "/checked", "")]
    [InlineData("add_header A 1; add_header B 2 always; location /no { return 404; }", "/no", "B: 2\r\n")]
    [InlineData("expires epoch;", "/checked", "Expires: Thu, 01 Jan 1970 00:00:01 GMT\r\nCache-Control: no-cache\r\n")]
    [InlineData("expires max;", "/checked", "Expires: Thu, 31 Dec 2037 23:55:55 GMT\r\nCache-Control: max-age=315360000\r\n")]
    [InlineData("expires $arg_e;", "/checked?e=max", "Expires: Thu, 31 Dec 2037 23:55:55 GMT\r\nCache-Control: max-age=315360000\r\n")]
    [InlineData("expires $arg_e;", "/checked?e=nonsense", "")]
    [InlineData("expires max; location /checked { expires off; }", "/checked", "")]
    public async Task Response_headers_follow_the_configuration(string settings, string target, string expected)
    {
        await using TestServer server = Start(settings);
        string response = await Get(server, target);
        string[] own = [.. response.Split("\r\n\r\n")[0].Split("\r\n").Skip(1).Where(l => l.Split(':')[0] is "A" or "B" or "Expires" or "Cache-Control")];
        Assert.Equal(expected, string.Concat(own.Select(l => l + "\r\n")));
    }

    [Theory]
    [InlineData("expires 1h;", "max-age=3600")]
    [InlineData("expires -1;", "no-cache")]
    [InlineData("expires @12h;", "max-age=")]
    public async Task Expiry_is_counted_from_now(string settings, string expected)
    {
        await using TestServer server = Start(settings);
        Assert.Contains("\r\nCache-Control: " + expected, await Get(server), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("limit_req zone=none;")]
    [InlineData("limit_conn none 1;")]
    [InlineData("limit_req burst=1;")]
    [InlineData("limit_req zone=one burst=x;")]
    [InlineData("limit_conn one 1;")]
    [InlineData("add_header Content-Length 5;")]
    [InlineData("add_header \"A B\" 5;")]
    [InlineData("add_header A \"x\ny\";")]
    [InlineData("add_header A 5 sometimes;")]
    [InlineData("expires soon;")]
    [InlineData("allow 10.0.0.1/8;")]
    [InlineData("deny nobody;")]
    [InlineData("", "limit_req_zone $x zone=two:32k rate=1r/s;")]
    [InlineData("", "limit_req_zone $host zone=two:1k rate=1r/s;")]
    [InlineData("", "limit_req_zone $host zone=two rate=1r/s;")]
    [InlineData("", "limit_req_zone $host zone=two:1m rate=0r/s;")]
    [InlineData("", "limit_req_zone $host zone=two:1m rate=r/s;")]
    [InlineData("", "limit_req_zone $host zone=one:1m rate=1r/s;")]
    public void Mistakes_are_found_when_the_configuration_loads(string settings, string http = "")
    {
        Exception error = Assert.ThrowsAny<Exception>(() => Start(settings, "limit_req_zone $host zone=one:32k rate=1r/s; " + http));
        Assert.IsAssignableFrom<Xunit.Sdk.IAssertionException>(error);
    }

    [Fact]
    public async Task A_client_cannot_add_header_lines()
    {
        await using TestServer server = Start("rewrite ^/r/(.*)$ /checked; add_header A $1;");
        string response = await Get(server, "/r/x%0D%0AEvil:%201");
        Assert.DoesNotContain("Evil", response, StringComparison.Ordinal);
        Assert.Equal("400", StatusOf(response));
    }

    /// <summary>Answers after the access phase, and waits if it is asked to.</summary>
    private sealed class CheckedFeature : IHttpFeature, IPhaseHandler
    {
        private static TaskCompletionSource s_continue = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static int s_waiting;

        public static int Waiting => Volatile.Read(ref s_waiting);

        public IReadOnlyList<Configuration.DirectiveSpec> Directives => [];

        public static void Continue()
        {
            Volatile.Write(ref s_waiting, 0);
            Interlocked.Exchange(ref s_continue, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).SetResult();
        }

        public void Inherit(Configuration.ConfigScope root)
        {
        }

        public void AddHandlers(Configuration.ConfigScope server, Configuration.ConfigScope location, HandlerSet handlers) => handlers.Add(Phase.Content, this);

        public async ValueTask<PhaseResult> HandleAsync(HttpExchange exchange)
        {
            if (exchange.Query.SequenceEqual("wait=1"u8))
            {
                Task wait = s_continue.Task;
                Interlocked.Increment(ref s_waiting);
                await wait;
            }

            exchange.SetResponse(200, default, "ok"u8.ToArray());
            return PhaseResult.Done;
        }
    }
}
