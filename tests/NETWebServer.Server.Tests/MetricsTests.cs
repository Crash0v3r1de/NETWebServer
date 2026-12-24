using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace NETWebServer.Server.Tests;

public class MetricsTests
{
    [Fact]
    public async Task The_numbers_add_up()
    {
        const string Config = """
            http {
                limit_req_zone $server_port zone=one:1m rate=1r/m;
                server {
                    listen 127.0.0.1:0;
                    location / { return 200 "hello"; }
                    location /limited { limit_req zone=one; return 200; }
                    location = /metrics { metrics; }
                }
            }
            """;
        using var server = new RunningServer(Config);
        string address = $"http://{server.Addresses[0]}";
        using var client = new HttpClient();
        for (int i = 0; i < 10; i++)
        {
            await client.GetAsync(new Uri(address + "/"), TestContext.Current.CancellationToken);
        }

        // The answer to "return" comes before the limit, as in nginx.
        await client.GetAsync(new Uri(address + "/limited"), TestContext.Current.CancellationToken);
        await client.PostAsync(new Uri(address + "/metrics"), new StringContent("x"), TestContext.Current.CancellationToken);
        server.Signal("reload");
        server.Configure("http { nonsense; }");
        server.Signal("reload");

        using HttpResponseMessage response = await client.GetAsync(new Uri(address + "/metrics"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Equal(11, Value(text, "requests_total{status=\"2xx\"}"));
        Assert.Equal(1, Value(text, "requests_total{status=\"4xx\"}"));
        Assert.Equal(12, Value(text, "request_duration_seconds_count"));
        Assert.Equal(12, Value(text, "request_duration_seconds_bucket{le=\"+Inf\"}"));
        Assert.InRange(Value(text, "request_duration_seconds_sum"), 0.000001, 60);
        Assert.InRange(Value(text, "sent_bytes_total"), 1000, 10_000);
        Assert.Equal(1, Value(text, "reloads_total{result=\"ok\"}"));
        Assert.Equal(1, Value(text, "reloads_total{result=\"failed\"}"));
        Assert.Equal(1, Value(text, "last_reload_failed"));
        Assert.Equal(1 << 20, Value(text, "memory_budget_used_bytes{use=\"store\"}"));
        Assert.Equal(0, Value(text, "limit_zone_entries{zone=\"one\",kind=\"rate\"}"));
        Assert.InRange(Value(text, "connections"), 1, 5);

        // Each line has the right form, and no series appears twice.
        string[] lines = text.TrimEnd('\n').Split('\n');
        Assert.All(lines, l => Assert.Matches(@"^(# (HELP|TYPE) netwebserver_\w+ .+|netwebserver_\w+(\{\w+=""[^""]*""(,\w+=""[^""]*"")*\})? [0-9.E+-]+)$", l));
        string[] series = [.. lines.Where(l => l[0] != '#').Select(l => l[..l.LastIndexOf(' ')])];
        Assert.Equal(series.Length, series.Distinct().Count());
        server.Signal("stop");
        server.AssertEnds();
    }

    private static double Value(string text, string series)
    {
        Match match = Regex.Match(text, "^netwebserver_" + Regex.Escape(series) + " (.*)$", RegexOptions.Multiline);
        Assert.True(match.Success, $"{series} is missing");
        return double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }
}
