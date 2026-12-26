#pragma warning disable CA1416 // Skipped where QUIC does not exist.
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using NETWebServer.Http.Features.Tests;

namespace NETWebServer.Server.Tests;

public sealed class Http3ProgramTests : IDisposable
{
    private readonly Certificates _files = new();
    private readonly string _tls;
    private readonly int _port;

    public Http3ProgramTests()
    {
        using X509Certificate2 authority = Certificates.Authority("Test");
        using X509Certificate2 certificate = Certificates.Issue(authority, "localhost");
        _tls = _files.Write("site", certificate);

        _port = FreePort();
    }

    public void Dispose() => _files.Dispose();

    /// <summary>A number that is free for both TCP and UDP. Windows reserves some for only one of them.</summary>
    private static int FreePort()
    {
        while (true)
        {
            // UDP gives any number, so that the next attempt gets another one.
            using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            int port = ((IPEndPoint)udp.LocalEndPoint!).Port;
            using var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                tcp.Bind(new IPEndPoint(IPAddress.Loopback, port));
                return port;
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.AccessDenied or SocketError.AddressAlreadyInUse)
            {
            }
        }
    }

    private static HttpClient Browser() => new(new SocketsHttpHandler { UseProxy = false, SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true } })
    {
        DefaultRequestVersion = HttpVersion.Version30,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        Timeout = TimeSpan.FromSeconds(10),
    };

    [Fact]
    public async Task Works_beside_TCP_and_across_reloads()
    {
        Assert.SkipUnless(QuicListener.IsSupported, "This system has no QUIC.");
        CancellationToken cancel = TestContext.Current.CancellationToken;
        string Config(string answer, string listen) => $"http {{ {_tls} server {{ {listen} location / {{ return 200 {answer}; }} }} }}";
        string tcp = $"listen 127.0.0.1:{_port} ssl;";
        string quic = $"listen 127.0.0.1:{_port} quic;";
        using var server = new RunningServer(Config("one", tcp + quic));
        server.Wait(() => server.ErrorLog.Contains($"listening on 127.0.0.1:{_port} for HTTP/3", StringComparison.Ordinal), "HTTP/3 did not start");
        var address = new Uri($"https://127.0.0.1:{_port}/");
        using HttpClient client = Browser();
        Assert.Equal("one", await client.GetStringAsync(address, cancel));
        using (var old = new HttpRequestMessage(HttpMethod.Get, address) { Version = HttpVersion.Version11 })
        using (HttpResponseMessage response = await client.SendAsync(old, cancel))
        {
            Assert.Equal("one", await response.Content.ReadAsStringAsync(cancel));
            Assert.Contains($":{_port}", response.Headers.GetValues("Alt-Svc").Single(), StringComparison.Ordinal);
        }

        server.Configure(Config("two", tcp + quic));
        Assert.Equal((0, "", ""), server.Signal("reload"));
        using HttpClient next = Browser();
        Assert.Equal("two", await next.GetStringAsync(address, cancel));

        // A second program must not quietly take a part of the clients.
        string prefix = Directory.CreateTempSubdirectory("nws-run-").FullName;
        Directory.CreateDirectory(Path.Combine(prefix, "conf"));
        File.WriteAllText(Path.Combine(prefix, "conf", "netwebserver.conf"), Config("three", quic));
        (int code, _, string error) = ServerProgram.Run("-p", prefix);
        Directory.Delete(prefix, true);
        Assert.Equal(1, code);
        Assert.Contains($"cannot listen on 127.0.0.1:{_port} for HTTP/3", error, StringComparison.Ordinal);

        // Only the listener for HTTP/3 goes away.
        server.Configure(Config("four", tcp));
        Assert.Equal((0, "", ""), server.Signal("reload"));
        Assert.Contains($"no longer listening on 127.0.0.1:{_port} for HTTP/3", server.ErrorLog, StringComparison.Ordinal);
        using HttpClient last = Browser();
        await Assert.ThrowsAsync<HttpRequestException>(() => last.GetStringAsync(address, cancel));
        using (var old = new HttpRequestMessage(HttpMethod.Get, address) { Version = HttpVersion.Version11 })
        using (HttpResponseMessage response = await last.SendAsync(old, cancel))
        {
            Assert.Equal("four", await response.Content.ReadAsStringAsync(cancel));
        }

        Assert.Equal(0, server.Signal("quit").ExitCode);
        server.AssertEnds();
    }

    [Fact]
    public async Task Both_kinds_of_wildcards_work_side_by_side()
    {
        Assert.SkipUnless(QuicListener.IsSupported && Socket.OSSupportsIPv6, "This system has no QUIC or no IPv6.");
        CancellationToken cancel = TestContext.Current.CancellationToken;
        using var server = new RunningServer($"http {{ {_tls} server {{ listen {_port} quic; return 200 v4; }} server {{ listen [::]:{_port} quic; return 200 v6; }} }}");
        server.Wait(() => server.ErrorLog.Contains($"[::]:{_port} for HTTP/3", StringComparison.Ordinal), "HTTP/3 did not start");
        using HttpClient client = Browser();
        Assert.Equal("v4", await client.GetStringAsync(new Uri($"https://127.0.0.1:{_port}/"), cancel));
        Assert.Equal("v6", await client.GetStringAsync(new Uri($"https://[::1]:{_port}/"), cancel));

        // As for TCP, "[::]" is only for IPv6.
        server.Configure($"http {{ {_tls} server {{ listen [::]:{_port} quic; return 200 v6; }} }}");
        Assert.Equal((0, "", ""), server.Signal("reload"));
        using HttpClient next = Browser();
        await Assert.ThrowsAnyAsync<Exception>(() => next.GetStringAsync(new Uri($"https://127.0.0.1:{_port}/"), cancel));
        Assert.Equal(0, server.Signal("quit").ExitCode);
        server.AssertEnds();
    }

    [Theory]
    [InlineData("listen 81 quic ssl;", "\"quic\" cannot be combined with \"ssl\"")]
    [InlineData("listen 81 quic proxy_protocol;", "\"quic\" cannot be combined with \"proxy_protocol\"")]
    [InlineData("listen 81 quic; ssl_protocols TLSv1.2;", "needs TLSv1.3")]
    [InlineData("listen 81 quic; http3_max_concurrent_streams 0;", "http3_max_concurrent_streams")]
    public void Refuses_what_cannot_work(string settings, string message)
    {
        Assert.SkipUnless(QuicListener.IsSupported, "This system has no QUIC.");
        string prefix = Directory.CreateTempSubdirectory("nws-run-").FullName;
        Directory.CreateDirectory(Path.Combine(prefix, "conf"));
        File.WriteAllText(Path.Combine(prefix, "conf", "netwebserver.conf"), $"http {{ {_tls} server {{ {settings} }} }}");
        (int code, _, string error) = ServerProgram.Run("-p", prefix, "-t");
        Directory.Delete(prefix, true);
        Assert.Equal(1, code);
        Assert.Contains(message, error, StringComparison.Ordinal);
    }

    [Fact]
    public void Says_what_is_missing()
    {
        Assert.SkipWhen(QuicListener.IsSupported, "This system has QUIC.");
        string prefix = Directory.CreateTempSubdirectory("nws-run-").FullName;
        Directory.CreateDirectory(Path.Combine(prefix, "conf"));
        File.WriteAllText(Path.Combine(prefix, "conf", "netwebserver.conf"), $"http {{ {_tls} server {{ listen 81 quic; }} }}");
        (int code, _, string error) = ServerProgram.Run("-p", prefix, "-t");
        Directory.Delete(prefix, true);
        Assert.Equal(1, code);
        Assert.Contains("HTTP/3 needs", error, StringComparison.Ordinal);
    }
}
