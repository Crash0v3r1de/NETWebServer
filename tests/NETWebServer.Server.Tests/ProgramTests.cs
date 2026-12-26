using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;

namespace NETWebServer.Server.Tests;

public sealed class ProgramTests : IDisposable
{
    private readonly string _prefix = Directory.CreateTempSubdirectory("nws-server-").FullName;

    public void Dispose() => Directory.Delete(_prefix, true);

    private void Configure(string text)
    {
        Directory.CreateDirectory(Path.Combine(_prefix, "conf"));
        File.WriteAllText(Path.Combine(_prefix, "conf", "netwebserver.conf"), text);
    }

    [Fact]
    public void Tests_and_prints_a_configuration()
    {
        Configure("events { worker_connections 100; }\n");
        Assert.Equal(0, ServerProgram.Run("-p", _prefix, "-t").ExitCode);
        (int code, string output, string error) = ServerProgram.Run("-p", _prefix, "-T");
        Assert.Equal(0, code);
        Assert.Contains("worker_connections 100;", output, StringComparison.Ordinal);
        Assert.Contains("test is successful", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Accepts_the_tuning_of_a_typical_nginx_file_but_not_its_user()
    {
        const string Usual = """
            worker_processes auto;
            events { worker_connections 768; multi_accept on; use epoll; }
            http {
                sendfile on; tcp_nopush on; tcp_nodelay on; ssl_prefer_server_ciphers on; types_hash_max_size 2048; server_names_hash_bucket_size 64;
                server { listen 127.0.0.1:0; location / { sendfile off; } }
            }
            """;
        Configure(Usual);
        (int code, _, string error) = ServerProgram.Run("-p", _prefix, "-t");
        Assert.Equal(0, code);
        Assert.Contains("\"sendfile\" is not needed", error, StringComparison.Ordinal);

        Configure("user www-data;\n" + Usual);
        (code, _, error) = ServerProgram.Run("-p", _prefix, "-t");
        Assert.Equal(1, code);
        Assert.Contains("never changes its account", error, StringComparison.Ordinal);

        Configure(Usual.Replace("sendfile off", "sendfile maybe", StringComparison.Ordinal));
        Assert.Equal(1, ServerProgram.Run("-p", _prefix, "-t").ExitCode);
    }

    [Fact]
    public void Refuses_a_bad_configuration_with_its_position()
    {
        Configure("pid x.pid;\nworker_conections 5;\n");
        (int code, _, string error) = ServerProgram.Run("-p", _prefix, "-t");
        Assert.Equal(1, code);
        Assert.Contains("unknown or unsupported directive \"worker_conections\"", error, StringComparison.Ordinal);
        Assert.Contains("netwebserver.conf:2:1", error, StringComparison.Ordinal);
        Assert.Equal(1, ServerProgram.Run("-p", _prefix).ExitCode);
    }

    [Fact]
    public void Refuses_one_log_file_with_two_overflow_settings()
    {
        Configure("""
            http {
                log_format a "$status";
                access_log logs/a.log a overflow=wait;
                access_log logs/../logs/a.log a overflow=drop;
                server { listen 127.0.0.1:0; }
            }
            """);
        (int code, _, string error) = ServerProgram.Run("-p", _prefix, "-t");
        Assert.Equal(1, code);
        Assert.Contains("already in use", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Reports_wrong_options_and_missing_files()
    {
        Assert.Equal(2, ServerProgram.Run("-x").ExitCode);
        Assert.Equal(2, ServerProgram.Run("-c").ExitCode);
        Assert.Equal(1, ServerProgram.Run("-p", _prefix, "-t").ExitCode);
        Assert.StartsWith("NETWebServer ", ServerProgram.Run("-v").Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Starts_serves_logs_and_stops_cleanly()
    {
        Configure("""
            error_log logs/error.log notice;
            pid run/server.pid;
            http {
                access_log logs/access.log;
                server { listen 127.0.0.1:0; location / { return 200 "Hello, World!"; } }
            }
            """);
        string log = Path.Combine(_prefix, "logs", "error.log");
        string pid = Path.Combine(_prefix, "run", "server.pid");
        using Process process = ServerProgram.Start("-p", _prefix);
        try
        {
            var clock = Stopwatch.StartNew();
            while (!(File.Exists(log) && ReadShared(log).Contains("E1001 started", StringComparison.Ordinal)))
            {
                Assert.False(process.HasExited, "the program stopped too early");
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), "the program did not start");
                await Task.Delay(50);
            }

            Assert.True(File.Exists(pid));
            if (!OperatingSystem.IsWindows())
            {
                // Neither may end the program.
                ServerProgram.Signal(process, "USR1");
                ServerProgram.Signal(process, "HUP");
                await Task.Delay(300);
                Assert.False(process.HasExited, "a signal ended the program");
            }

            string address = Regex.Match(ReadShared(log), @"listening on (127\.0\.0\.1:\d+)").Groups[1].Value;
            using (var client = new HttpClient())
            {
                using HttpResponseMessage response = await client.GetAsync(new Uri($"http://{address}/a?b"));
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal("Hello, World!", await response.Content.ReadAsStringAsync());
            }

            ServerProgram.RequestStop(process);
            Assert.True(process.WaitForExit(10_000), "the program did not stop");
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }

        Assert.False(File.Exists(pid));
        Assert.Contains("E1003 stopped", ReadShared(log), StringComparison.Ordinal);
        Assert.Contains("\"GET /a?b HTTP/1.1\" 200", ReadShared(Path.Combine(_prefix, "logs", "access.log")), StringComparison.Ordinal);
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
