using System.Net.Sockets;
using System.Text;

namespace NETWebServer.Server.Tests;

public class ControlTests
{
    private const string Hello = """
        http {
            access_log logs/access.log;
            server { listen 127.0.0.1:0; return 200 "ANSWER"; }
        }
        """;

    private static string Answering(string answer) => Hello.Replace("ANSWER", answer, StringComparison.Ordinal);

    [Fact]
    public async Task Reload_changes_the_answers_of_an_open_connection()
    {
        using var server = new RunningServer(Answering("one"));
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", server.Port(0));
        Assert.Contains("one", await AskAsync(client), StringComparison.Ordinal);

        server.Configure(Answering("two"));
        Assert.Equal((0, "", ""), server.Signal("reload"));
        Assert.Contains("two", await AskAsync(client), StringComparison.Ordinal);
        Assert.Contains("E1005", server.ErrorLog, StringComparison.Ordinal);

        Assert.Equal(0, server.Signal("quit").ExitCode);
        server.AssertEnds();
        Assert.False(File.Exists(Path.Combine(server.Prefix, "run", "control.sock")));
    }

    [Fact]
    public async Task A_copy_of_a_request_survives_a_reload_but_does_not_keep_the_server_running()
    {
        using var shadow = new TcpListener(System.Net.IPAddress.Loopback, 0);
        shadow.Start();
        using var server = new RunningServer($$"""
            http { server { listen 127.0.0.1:0;
                location / { mirror /copy; root .; }
                location = /copy { internal; proxy_pass http://{{shadow.LocalEndpoint}}$request_uri; }
            } }
            """);
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", server.Port(0));
        CancellationToken cancel = TestContext.Current.CancellationToken;
        var copies = new List<TcpClient>();
        byte[] buffer = new byte[4096];
        for (int i = 0; i < 2; i++)
        {
            await AskAsync(client);
            copies.Add(await shadow.AcceptTcpClientAsync(cancel).AsTask().WaitAsync(TimeSpan.FromSeconds(10), cancel));
            int count = await copies[i].GetStream().ReadAsync(buffer, cancel);
            Assert.StartsWith("GET / HTTP/1.1", Encoding.ASCII.GetString(buffer, 0, count), StringComparison.Ordinal);
        }

        server.Configure(Answering("two"));
        Assert.Equal((0, "", ""), server.Signal("reload"));
        Assert.Contains("two", await AskAsync(client), StringComparison.Ordinal);

        // The other server answers after the configuration of the copy has gone.
        await copies[0].GetStream().WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray(), cancel);
        Assert.Contains("two", await AskAsync(client), StringComparison.Ordinal);
        Assert.DoesNotContain("[crit]", server.ErrorLog, StringComparison.Ordinal);

        Assert.Equal(0, server.Signal("quit").ExitCode);
        server.AssertEnds();
        copies.ForEach(c => c.Dispose());
    }

    [Fact]
    public async Task Logs_can_go_to_a_syslog_server()
    {
        using var syslog = new UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        string address = $"syslog:server={syslog.Client.LocalEndPoint},tag=web";
        using var server = new RunningServer($$"""
            error_log {{address}} notice;
            http { access_log {{address}},facility=local0; access_log {{address}}; server { listen 127.0.0.1:0; return 200 "one"; } }
            """);
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", server.Port(0));
        await AskAsync(client);
        Assert.Equal((0, "", ""), server.Signal("reload"));
        var seen = new List<string>();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!(seen.Exists(s => s.StartsWith("<134>", StringComparison.Ordinal)) && seen.Exists(s => s.StartsWith("<190>", StringComparison.Ordinal))
            && seen.Exists(s => s.Contains("E1005", StringComparison.Ordinal))))
        {
            try
            {
                seen.Add(Encoding.UTF8.GetString((await syslog.ReceiveAsync(limit.Token)).Buffer));
            }
            catch (OperationCanceledException)
            {
                Assert.Fail($"something is missing in: {string.Join(" / ", seen)}");
            }
        }

        Assert.Contains(seen, s => s.StartsWith("<189>", StringComparison.Ordinal) && s.Contains(" web: ", StringComparison.Ordinal) && s.Contains("[notice]", StringComparison.Ordinal));
        Assert.All(seen, s => Assert.DoesNotContain('\n', s));
        Assert.Equal(0, server.Signal("quit").ExitCode);
        server.AssertEnds();
    }

    [Fact]
    public async Task A_bad_configuration_changes_nothing_and_is_explained()
    {
        using var server = new RunningServer(Answering("one"));
        server.Configure("http {\n server { listen 127.0.0.1:0; retrun 200; }\n}\n");
        (int code, _, string error) = server.Signal("reload");
        Assert.Equal(1, code);
        Assert.Contains("\"retrun\"", error, StringComparison.Ordinal);
        Assert.Contains("netwebserver.conf:3:", error, StringComparison.Ordinal);

        // Valid, but it cannot be put into use: another program has the address.
        using var other = new TcpListener(System.Net.IPAddress.Loopback, 0);
        other.Start();
        server.Configure($$"""http { server { listen 127.0.0.1:0; return 200 "two"; } server { listen {{other.LocalEndpoint}}; } }""");
        (code, _, error) = server.Signal("reload");
        Assert.Equal(1, code);
        Assert.Contains($"cannot listen on {other.LocalEndpoint}", error, StringComparison.Ordinal);

        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", server.Port(0));
        Assert.Contains("one", await AskAsync(client), StringComparison.Ordinal);
        Assert.Contains("E1006", server.ErrorLog, StringComparison.Ordinal);

        // The broken file must not get in the way of stopping.
        server.Configure("http { nonsense }");
        Assert.Equal(1, server.Signal("reload").ExitCode);
        Assert.Equal("ok", await server.ControlAsync("stop\n"));
        server.AssertEnds();
    }

    [Fact]
    public async Task Listeners_logs_and_connections_follow_the_configuration()
    {
        using var server = new RunningServer(Answering("one") + "pid run/a.pid;\n");
        int first = server.Port(0);
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", first);
        await AskAsync(client);

        using var free = new TcpListener(System.Net.IPAddress.Loopback, 0);
        free.Start();
        string address = free.LocalEndpoint.ToString()!;
        free.Stop();
        server.Configure($$"""
            pid run/b.pid;
            audit_log logs/other-audit.log;
            http { access_log logs/second.log; server { listen {{address}}; return 200 "moved"; } }
            """);
        Assert.Equal((0, "", ""), server.Signal("reload"));
        Assert.Equal(address, server.Addresses[1]);
        Assert.False(File.Exists(Path.Combine(server.Prefix, "run", "a.pid")));
        Assert.True(File.Exists(Path.Combine(server.Prefix, "run", "b.pid")));

        // The old address is closed, and so is the connection that waited on it.
        Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        using var late = new TcpClient();
        await Assert.ThrowsAnyAsync<SocketException>(() => late.ConnectAsync("127.0.0.1", first));

        using var second = new TcpClient();
        await second.ConnectAsync("127.0.0.1", server.Port(1));
        Assert.Contains("moved", await AskAsync(second), StringComparison.Ordinal);

        // The old access log is closed once nothing uses it.
        string old = Path.Combine(server.Prefix, "logs", "access.log");
        Assert.Contains("\"GET / HTTP/1.1\" 200", RunningServer.Read(old), StringComparison.Ordinal);
        Assert.Contains("audit-end", RunningServer.Read(server.AuditFile), StringComparison.Ordinal);
        server.Signal("stop");
        server.AssertEnds();
        Assert.Contains("\"GET / HTTP/1.1\" 200", RunningServer.Read(Path.Combine(server.Prefix, "logs", "second.log")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Quit_lets_a_request_finish_and_stop_does_not_wait()
    {
        // The second request is delayed for about three seconds.
        const string Slow = """
            worker_shutdown_timeout 20s;
            http {
                limit_req_zone $server_port zone=one:1m rate=20r/m;
                server { listen 127.0.0.1:0; location / { root PREFIX; limit_req zone=one burst=5; } }
            }
            """;
        foreach (string command in (string[])["quit", "stop"])
        {
            using var server = new RunningServer(Slow);
            File.WriteAllText(Path.Combine(server.Prefix, "a.txt"), "content");
            using var client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", server.Port(0));
            NetworkStream stream = client.GetStream();
            await stream.WriteAsync("GET /a.txt HTTP/1.1\r\nHost: a\r\n\r\nGET /a.txt HTTP/1.1\r\nHost: b\r\n\r\n"u8.ToArray());
            // With the first answer here, the server has begun with the second request.
            using var reader = new StreamReader(stream);
            Assert.Equal("HTTP/1.1 200 OK", await reader.ReadLineAsync());
            await Task.Delay(200);
            Assert.Equal(0, server.Signal(command).ExitCode);
            if (command == "quit")
            {
                Assert.False(server.Process.HasExited);
                string answer = await reader.ReadToEndAsync();
                Assert.Equal(3, answer.Split("content").Length);
            }

            Assert.True(server.Process.WaitForExit(5000));
            Assert.Equal(0, server.Process.ExitCode);
        }
    }

    [Fact]
    public async Task The_control_socket_refuses_nonsense_and_a_second_server()
    {
        using var server = new RunningServer(Answering("one"));
        Assert.StartsWith("failed\n", await server.ControlAsync("format c:\n"), StringComparison.Ordinal);
        Assert.StartsWith("failed\n", await server.ControlAsync(new string('x', 100)), StringComparison.Ordinal);
        (int code, _, string error) = ServerProgram.Run("-p", server.Prefix);
        Assert.Equal(1, code);
        Assert.Contains("another server is already using", error, StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(server.Prefix, "run", "control.sock")));
        }

        // A server that was killed leaves its socket behind. The next one must still start.
        server.Process.Kill();
        server.Process.WaitForExit();
        (code, _, error) = server.Signal("reload");
        Assert.Equal(1, code);
        Assert.Contains("cannot reach a running server", error, StringComparison.Ordinal);
        using var next = ServerProgram.Start("-p", server.Prefix);
        for (int i = 0; i < 300 && server.Signal("quit").ExitCode != 0; i++)
        {
            await Task.Delay(50);
        }

        Assert.True(next.WaitForExit(10_000));
        Assert.Equal(0, next.ExitCode);
    }

    [Fact]
    public void Commands_are_in_the_audit_log_which_shows_changes()
    {
        using var server = new RunningServer(Answering("one"));
        server.Signal("reload");
        server.Signal("reopen");
        server.Configure("http { nonsense; }");
        server.Signal("reload");
        server.Signal("quit");
        server.AssertEnds();

        string[] lines = File.ReadAllLines(server.AuditFile);
        Assert.Equal(["start ok", "reload ok", "reopen ok", "reload failed", "quit ok"], lines.Select(l => string.Join(' ', l.Split(' ')[2..4])));
        Assert.All(lines[1..], l => Assert.Contains("by=\"control socket", l, StringComparison.Ordinal));
        Assert.Contains("nonsense", lines[3], StringComparison.Ordinal);
        Assert.Equal(0, ServerProgram.Run("--check-audit", server.AuditFile).ExitCode);

        lines[3] = lines[3].Replace("failed", "ok", StringComparison.Ordinal);
        File.WriteAllLines(server.AuditFile, lines);
        (int code, _, string error) = ServerProgram.Run("--check-audit", server.AuditFile);
        Assert.Equal(1, code);
        Assert.Contains(":4: entry 4 was changed", error, StringComparison.Ordinal);
    }

    private static async Task<string> AskAsync(TcpClient client)
    {
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync("GET / HTTP/1.1\r\nHost: a\r\n\r\n"u8.ToArray());
        byte[] buffer = new byte[4096];
        int length = 0;
        while (true)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(length)).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(count > 0, "the connection was closed");
            length += count;
            string text = Encoding.ASCII.GetString(buffer, 0, length);
            int head = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (head > 0 && length >= head + 4 + int.Parse(System.Text.RegularExpressions.Regex.Match(text, @"Content-Length: (\d+)").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
            {
                return text;
            }
        }
    }
}
