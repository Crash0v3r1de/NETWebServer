using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using NETWebServer.Http.Features.Tests;

namespace NETWebServer.Server.Tests;

/// <summary>The main promise of a reload: clients never notice it.</summary>
public class ReloadTests(ITestOutputHelper output)
{
    private const int Reloads = 1000;

    /// <summary>On Linux the private memory includes ranges that are only reserved, so the resident memory tells more there.</summary>
    private static long Memory(Process process) => OperatingSystem.IsWindows() ? process.PrivateMemorySize64 : process.WorkingSet64;

    [Fact]
    public void Relative_certificate_paths_start_in_the_configuration_directory()
    {
        using var certificates = new Certificates();
        using X509Certificate2 authority = Certificates.Authority("Path CA");
        using X509Certificate2 own = Certificates.Issue(authority, "one.test");
        certificates.Write("one", own);
        string prefix = Directory.CreateTempSubdirectory("nws-path-").FullName;
        try
        {
            string conf = Directory.CreateDirectory(Path.Combine(prefix, "conf")).FullName;
            File.Copy(Path.Combine(certificates.Root, "one.pem"), Path.Combine(conf, "one.pem"));
            File.Copy(Path.Combine(certificates.Root, "one.key"), Path.Combine(conf, "one.key"));
            File.WriteAllText(
                Path.Combine(conf, "netwebserver.conf"),
                "http { server { listen 127.0.0.1:0 ssl; ssl_certificate one.pem; ssl_certificate_key one.key; } }");
            (int code, _, string error) = ServerProgram.Run("-p", prefix, "-t");
            Assert.True(code == 0, error);
        }
        finally
        {
            Directory.Delete(prefix, true);
        }
    }

    [Fact]
    public async Task A_chain_that_is_added_later_is_sent_after_a_reload_or_a_warning_is_logged()
    {
        using var certificates = new Certificates();
        using X509Certificate2 authority = Certificates.Authority("Chain CA");
        using X509Certificate2 middle = Certificates.Authority("Chain middle " + Guid.NewGuid().ToString("N"), authority);
        using X509Certificate2 own = Certificates.Issue(middle, "one.test");
        string Config(string certificate) => $"http {{ server {{ listen 127.0.0.1:0 ssl; {certificate} return 200; }} }}";
        async Task<bool> IsChainSentAsync(int port)
        {
            bool found = false;
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, TestContext.Current.CancellationToken);
            await using var stream = new SslStream(client.GetStream(), false, (_, _, chain, _) =>
            {
                found = chain!.ChainPolicy.ExtraStore.Any(c => c.Thumbprint == middle.Thumbprint);
                return true;
            });
            await stream.AuthenticateAsClientAsync("one.test");
            return found;
        }

        try
        {
            using var server = new RunningServer(Config(certificates.Write("one", own)));
            Assert.False(await IsChainSentAsync(server.Port(0)));
            server.Configure(Config(certificates.Write("one", own, middle)));
            (int code, _, string error) = server.Signal("reload");
            Assert.True(code == 0, error);
            if (OperatingSystem.IsWindows())
            {
                server.Wait(() => server.ErrorLog.Contains("until the server is restarted", StringComparison.Ordinal), "no warning");
            }
            else
            {
                Assert.True(await IsChainSentAsync(server.Port(0)));
            }
        }
        finally
        {
            Certificates.Forget(middle);
        }
    }

    [Fact]
    public async Task A_static_site_over_https_loses_no_request_in_1000_reloads()
    {
        using var certificates = new Certificates();
        using X509Certificate2 authority = Certificates.Authority("Reload CA");
        using X509Certificate2 first = Certificates.Issue(authority, "one.test");
        using X509Certificate2 second = Certificates.Issue(authority, "two.test");
        string[] keys = [certificates.Write("one", first), certificates.Write("two", second)];
        var files = new Dictionary<string, byte[]>
        {
            ["index.html"] = "<html><body>A page</body></html>"u8.ToArray(),
            ["css/site.css"] = RandomNumberGenerator.GetBytes(20_000),
            ["img/large.bin"] = RandomNumberGenerator.GetBytes(3_000_000),
            ["a b/ü.txt"] = "name"u8.ToArray(),
        };

        string Config(int version) => $$"""
            worker_connections {{1000 + version % 2}};
            http {
                access_log logs/access{{version % 3}}.log;
                limit_req_zone $binary_remote_addr zone=all:1m rate=100000r/s;
                open_file_cache max=100;
                server {
                    listen 127.0.0.1:0 ssl;
                    {{keys[version / 10 % 2]}}
                    root PREFIX/site;
                    limit_req zone=all burst=1000 nodelay;
                    add_header X-Version {{version}};
                    location /img/ { add_header X-Version {{version}}; expires 1h; }
                }
                {{(version % 4 == 0 ? "server { listen 127.0.0.2:0; return 200; }" : "")}}
            }
            """;

        using var server = new RunningServer(Config(0));
        foreach ((string name, byte[] content) in files)
        {
            string path = Path.Combine(server.Prefix, "site", name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, content, TestContext.Current.CancellationToken);
        }

        string address = $"https://{server.Addresses[0]}/";
        var names = new ConcurrentDictionary<string, int>();
        var problems = new ConcurrentQueue<string>();
        long served = 0;
        int newest = 0;
        using var stop = new CancellationTokenSource();

        // Half of the clients keep their connections; the others make a new one for each request.
        async Task ClientAsync(int number)
        {
            while (!stop.IsCancellationRequested)
            {
                using var handler = new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.None };
                handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    names.AddOrUpdate(certificate!.Subject, 1, (_, n) => n + 1);
                    return true;
                };
                using var client = new HttpClient(handler);
                for (int i = 0; i < (number % 2 == 0 ? int.MaxValue : 1) && !stop.IsCancellationRequested; i++)
                {
                    foreach ((string name, byte[] content) in files)
                    {
                        try
                        {
                            int atLeast = Volatile.Read(ref newest);
                            using HttpResponseMessage response = await client.GetAsync(new Uri(address + Uri.EscapeDataString(name).Replace("%2F", "/", StringComparison.Ordinal)));
                            byte[] body = await response.Content.ReadAsByteArrayAsync();
                            int version = int.Parse(response.Headers.GetValues("X-Version").Single(), System.Globalization.CultureInfo.InvariantCulture);
                            if (response.StatusCode != HttpStatusCode.OK || !body.AsSpan().SequenceEqual(content) || version < atLeast)
                            {
                                problems.Enqueue($"{name}: {(int)response.StatusCode}, {body.Length} bytes, version {version}, expected at least {atLeast}");
                            }
                        }
                        catch (Exception e)
                        {
                            problems.Enqueue($"{name}: {e}");
                        }

                        Interlocked.Increment(ref served);
                    }
                }

                // Windows keeps each port back for two minutes. Without a pause the clients would use up all of them.
                await Task.Delay(25);
            }
        }

        Task[] clients = [.. Enumerable.Range(0, 8).Select(n => Task.Run(() => ClientAsync(n)))];
        var clock = Stopwatch.StartNew();
        long memoryEarly = 0;
        for (int version = 1; version <= Reloads; version++)
        {
            server.Configure(Config(version));
            string answer = await server.ControlAsync("reload\n");
            Assert.True(answer == "ok", $"reload {version}: \"{answer}\", the program {(server.Process.HasExited ? $"ended with code {server.Process.ExitCode}" : "runs")}: {server.ErrorLog}");
            Volatile.Write(ref newest, version);
            if (version == Reloads / 2)
            {
                // Before this the server is still warming up: compiling, and filling its pools.
                server.Process.Refresh();
                memoryEarly = Memory(server.Process);
            }
        }

        output.WriteLine($"{Reloads} reloads in {clock.Elapsed.TotalSeconds:F1} s, {served} requests");
        await stop.CancelAsync();
        await Task.WhenAll(clients);
        server.Process.Refresh();
        output.WriteLine($"memory: {memoryEarly >> 20} MB after {Reloads / 2} reloads, {Memory(server.Process) >> 20} MB at the end");

        foreach (string problem in problems.Take(5))
        {
            output.WriteLine(problem);
        }

        Assert.Empty(problems.Select(p => p.Split('\n')[0]).Take(5));
        Assert.True(served > Reloads, $"only {served} requests");
        Assert.Equal(["CN=one.test", "CN=two.test"], names.Keys.Order());
        Assert.True(Memory(server.Process) < memoryEarly + (20 << 20), "memory grows with each reload");
        server.Signal("quit");
        server.AssertEnds();
        Assert.DoesNotContain("[error]", server.ErrorLog, StringComparison.Ordinal);

        // Every request is in one of the logs, although the log changed all the time.
        long logged = Enumerable.Range(0, 3).Sum(i => RunningServer.Read(Path.Combine(server.Prefix, "logs", $"access{i}.log")).Split('\n').LongCount(l => l.Contains("\" 200 ", StringComparison.Ordinal)));
        Assert.Equal(served, logged);
    }
}
