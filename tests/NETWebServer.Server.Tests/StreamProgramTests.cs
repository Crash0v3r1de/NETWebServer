using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NETWebServer.Server.Tests;

public class StreamProgramTests
{
    private static async Task<string> AskAsync(Socket client, Socket behind, string text)
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;
        byte[] buffer = new byte[100];
        await client.SendAsync(Encoding.ASCII.GetBytes(text), cancel);
        int count = await behind.ReceiveAsync(buffer, cancel).AsTask().WaitAsync(TimeSpan.FromSeconds(10), cancel);
        return Encoding.ASCII.GetString(buffer, 0, count);
    }

    [Fact]
    public async Task A_session_survives_reloads_and_ends_with_the_server()
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;
        using var backend = new TcpListener(IPAddress.Loopback, 0);
        backend.Start();
        string stream = $$"""stream { upstream db { server {{backend.LocalEndpoint}}; } server { listen 127.0.0.1:0; proxy_pass db; } }""";
        const string Http = """http { server { listen 127.0.0.1:0; location / { return 200 "one"; } location = /metrics { metrics; } } }""";
        using var server = new RunningServer("worker_shutdown_timeout 1s; " + stream);
        int port = server.Port(0);
        using var client = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(IPAddress.Loopback, port, cancel);
        using Socket behind = await backend.AcceptSocketAsync(cancel);
        Assert.Equal("one", await AskAsync(client, behind, "one"));

        // The same address becomes one for HTTP.
        server.Configure("worker_shutdown_timeout 1s; " + Http);
        Assert.Equal((0, "", ""), server.Signal("reload"));
        using var http = new HttpClient();
        Assert.Equal("one", await http.GetStringAsync(new Uri($"http://127.0.0.1:{port}/"), cancel));
        Assert.Equal("two", await AskAsync(client, behind, "two"));

        // And both exist, with the TCP proxy at another address.
        server.Configure("worker_shutdown_timeout 1s; " + Http + stream.Replace("127.0.0.1:0", "127.0.0.2:0", StringComparison.Ordinal));
        Assert.Equal((0, "", ""), server.Signal("reload"));
        string metrics = await http.GetStringAsync(new Uri($"http://127.0.0.1:{port}/metrics"), cancel);
        Assert.Contains("stream_active_sessions 1\n", metrics, StringComparison.Ordinal);
        Assert.Contains("stream_upstream_active_requests{upstream=\"db\"", metrics, StringComparison.Ordinal);

        Assert.Equal(0, server.Signal("quit").ExitCode);
        server.AssertEnds();
        string log = RunningServer.Read(Path.Combine(server.Prefix, "logs", "stream.log"));
        Assert.Contains($" TCP 200 0 6 ", log, StringComparison.Ordinal);
        Assert.Contains($"\"{backend.LocalEndpoint}\"", log, StringComparison.Ordinal);
        Assert.DoesNotContain("[crit]", server.ErrorLog, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http { server { listen 127.0.0.1:81; } } stream { server { listen 81; proxy_pass a:1; } }")]
    [InlineData("http { server { listen 81; } } stream { server { listen 81; proxy_pass a:1; } }")]
    [InlineData("stream { server { listen 81; proxy_pass a:1; } server { listen 127.0.0.1:81; proxy_pass a:1; } }")]
    public void One_address_cannot_be_used_twice(string config)
    {
        string prefix = Directory.CreateTempSubdirectory("nws-run-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(prefix, "conf"));
            File.WriteAllText(Path.Combine(prefix, "conf", "netwebserver.conf"), config);
            (int code, _, string error) = ServerProgram.Run("-p", prefix, "-t");
            Assert.Equal(1, code);
            Assert.Contains(":81 in the \"stream\" block is already covered by another \"listen\"", error, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(prefix, true);
        }
    }
}
