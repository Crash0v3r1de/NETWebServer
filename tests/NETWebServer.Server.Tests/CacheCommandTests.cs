using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NETWebServer.Server.Tests;

/// <summary>The cache of the real program: what survives, and how it is purged.</summary>
public sealed class CacheCommandTests
{
    /// <summary>One server is its own backend. Every answer of the backend has another number.</summary>
    private const string Configuration = """
        http {
            proxy_cache_path cache levels=1:2 keys_zone=pages:1m max_size=10m;
            server { listen 127.0.0.1:0; add_header X-Cache $upstream_cache_status;
                location = /metrics { metrics; }
                location / { proxy_pass http://BACKEND; proxy_cache pages; } }
        }
        """;

    [Fact]
    public async Task Survives_a_reload_and_is_purged()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _ = AnswerAsync(listener);
        string configuration = Configuration.Replace("BACKEND", listener.LocalEndpoint.ToString(), StringComparison.Ordinal);
        using var server = new RunningServer(configuration);
        Assert.Equal("MISS answer 1", await AskAsync(server.Addresses[^1], "/a"));
        Assert.Equal("MISS answer 2", await AskAsync(server.Addresses[^1], "/b"));
        Assert.Equal((0, "", ""), server.Signal("reload"));
        string address = server.Addresses[^1];
        Assert.Equal("HIT answer 1", await AskAsync(address, "/a"));

        Assert.Equal("ok", await server.ControlAsync("purge pages key http://site.test/a\n"));
        Assert.Equal("MISS answer 3", await AskAsync(address, "/a"));
        Assert.Equal("HIT answer 2", await AskAsync(address, "/b"));
        Assert.Equal("ok", await server.ControlAsync("purge pages tag group\n"));
        Assert.Equal("MISS answer 4", await AskAsync(address, "/a"));
        Assert.Equal((0, "", ""), Send(server, "pages", "all"));
        Assert.Equal("MISS answer 5", await AskAsync(address, "/a"));

        using (var client = new HttpClient())
        {
            // A request is counted just after its response was sent.
            string metrics = "";
            for (int i = 0; i < 100 && !metrics.Contains("status=\"miss\"} 5\n", StringComparison.Ordinal); i++)
            {
                await Task.Delay(i == 0 ? 0 : 50, TestContext.Current.CancellationToken);
                metrics = await client.GetStringAsync(new Uri($"http://{address}/metrics"), TestContext.Current.CancellationToken);
            }

            Assert.Contains("netwebserver_cache_requests_total{cache=\"pages\",status=\"hit\"} 2\n", metrics, StringComparison.Ordinal);
            Assert.Contains("netwebserver_cache_requests_total{cache=\"pages\",status=\"miss\"} 5\n", metrics, StringComparison.Ordinal);
            Assert.Contains("netwebserver_cache_entries{cache=\"pages\"} 1\n", metrics, StringComparison.Ordinal);
        }

        (int code, _, string error) = Send(server, "other", "prefix", "http://");
        Assert.Equal(1, code);
        Assert.Contains("\"other\"", error, StringComparison.Ordinal);
        Assert.NotEqual(0, Send(server, "pages").ExitCode);
        Assert.NotEqual(0, Send(server, "pages", "all", "more").ExitCode);
        Assert.StartsWith("failed", await server.ControlAsync("purge pages\n"), StringComparison.Ordinal);
        Assert.Contains(" purge ok ", RunningServer.Read(server.AuditFile), StringComparison.Ordinal);
        Assert.Contains(" purge failed ", RunningServer.Read(server.AuditFile), StringComparison.Ordinal);
        server.Signal("stop");
        server.AssertEnds();
    }

    private static (int ExitCode, string Output, string Error) Send(RunningServer server, params string[] what) =>
        ServerProgram.Run(["-p", server.Prefix, "-s", "purge", .. what]);

    private static async Task<string> AskAsync(string address, string path)
    {
        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://{address}{path}");
        request.Headers.Host = "site.test";
        using HttpResponseMessage response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        return $"{response.Headers.GetValues("X-Cache").Single()} {await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)}";
    }

    private static async Task AnswerAsync(TcpListener listener)
    {
        int count = 0;
        try
        {
            while (true)
            {
                using TcpClient client = await listener.AcceptTcpClientAsync();
                Stream stream = client.GetStream();
                byte[] buffer = new byte[4096];
                _ = await stream.ReadAsync(buffer);
                string body = $"answer {++count}";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nConnection: close\r\nCache-Control: max-age=600\r\nCache-Tag: one, group\r\nContent-Length: {body.Length}\r\n\r\n{body}"));
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException or IOException)
        {
        }
    }
}
