using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using NETWebServer.Http.Features.Tests;
using NETWebServer.Http.Server.Tests;
using NETWebServer.Upstream;

namespace NETWebServer.Proxy.Tests;

/// <summary>WebSocket, TLS to the other server, and the PROXY protocol.</summary>
public sealed class ConnectionTests : ProxyTest
{
    private const string Upgrade = "proxy_set_header Upgrade $http_upgrade; proxy_set_header Connection upgrade;";
    private const string Handshake = "GET /chat HTTP/1.1\r\nHost: a\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n";

    private static async Task Echo(Call call)
    {
        call.Keep = false;
        await call.Send("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: x\r\n\r\nwelcome;");
        byte[] buffer = new byte[4096];
        int count;
        while ((count = await call.Stream.ReadAsync(buffer)) > 0)
        {
            await call.Stream.WriteAsync(buffer.AsMemory(0, count));
        }
    }

    [Theory]
    [InlineData(SocketError.AddressAlreadyInUse, UpstreamProblem.LocalLimit)]
    [InlineData(SocketError.AddressNotAvailable, UpstreamProblem.LocalLimit)]
    [InlineData(SocketError.TooManyOpenSockets, UpstreamProblem.LocalLimit)]
    [InlineData(SocketError.NoBufferSpaceAvailable, UpstreamProblem.LocalLimit)]
    [InlineData(SocketError.ConnectionRefused, UpstreamProblem.Error)]
    [InlineData(SocketError.HostUnreachable, UpstreamProblem.Error)]
    [InlineData(SocketError.TimedOut, UpstreamProblem.Timeout)]
    public void A_shortage_on_this_machine_is_not_the_servers_fault(SocketError error, UpstreamProblem expected)
    {
        UpstreamProblem problem = UpstreamProblems.Explain(error).Problem;
        Assert.Equal(expected, problem);
        Assert.Equal(expected != UpstreamProblem.LocalLimit, problem.IsServersFault());
    }

    [Fact]
    public async Task Passes_websockets_on()
    {
        await using var backend = new Backend(Echo);
        await using TestServer server = Start(backend, Upgrade);
        using Client client = await server.ConnectAsync();
        await client.SendAsync(Handshake + "early;");
        string head = await client.ReadUntilAsync("\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 101 ", head, StringComparison.Ordinal);
        Assert.Contains("Upgrade: websocket\r\n", head, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Connection: upgrade\r\n", head, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Sec-WebSocket-Accept: x\r\n", head, StringComparison.Ordinal);
        await client.ReadUntilAsync("welcome;early;");
        Assert.Equal("websocket", backend.Last.Header("Upgrade"));
        for (int i = 0; i < 50; i++)
        {
            string message = $"{i}{new string('m', i * 200)};";
            await client.SendAsync(message);
            Assert.Equal(message, await client.ReadUntilAsync(";"));
        }

        // An idle connection keeps only its request head, for the log.
        await TestServer.Eventually(() => server.Buffers.Rented == 1, $"{server.Buffers.Rented} buffers are in use");
        client.Dispose();
        await TestServer.Eventually(() => backend.Open == 0, "both sides end");
        await TestServer.Eventually(() => server.AccessLog.Contains("|101|", StringComparison.Ordinal), "it is logged");
    }

    [Fact]
    public async Task Ends_silent_websockets()
    {
        await using var backend = new Backend(Echo);
        await using TestServer server = Start(backend, Upgrade + "proxy_read_timeout 500ms;");
        using Client client = await server.ConnectAsync();
        await client.SendAsync(Handshake);
        await client.ReadUntilAsync("welcome;");
        var clock = Stopwatch.StartNew();
        for (int i = 0; i < 5; i++)
        {
            await Task.Delay(200);
            await client.SendAsync("x;");
            await client.ReadUntilAsync("x;");
        }

        clock.Restart();
        await client.ReadToEndAsync();
        Assert.InRange(clock.ElapsedMilliseconds, 300, 3000);
        await TestServer.Eventually(() => backend.Open == 0, "both sides end");
    }

    [Theory]
    [InlineData("h2c", "Upgrade, HTTP2-Settings", Upgrade)]
    [InlineData("websocket, h2c", "Upgrade", Upgrade)]
    [InlineData("websocket", "close", Upgrade)]
    [InlineData("websocket", "Upgrade", "")]
    public async Task Does_not_change_to_anything_else(string protocol, string connection, string settings)
    {
        await using var backend = new Backend();
        await using TestServer server = Start(backend, settings);
        using Client client = await server.ConnectAsync();
        await client.SendAsync($"GET / HTTP/1.1\r\nHost: a\r\nConnection: {connection}\r\nUpgrade: {protocol}\r\nHTTP2-Settings: AAMAAABkAAQAoAAAAAIAAAAA\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200", await client.ReadUntilAsync("ok"), StringComparison.Ordinal);
        Assert.Null(backend.Last.Header("Upgrade"));
        Assert.Null(backend.Last.Header("Connection"));
        Assert.Null(backend.Last.Header("HTTP2-Settings"));
    }

    [Fact]
    public async Task A_refused_upgrade_is_an_ordinary_answer()
    {
        // The client goes on as if it had been accepted, which must not open a way past the rules.
        await using var backend = new Backend(c => c.Reply("no", status: "426 Upgrade Required"));
        await using TestServer server = Start(backend, Upgrade);
        string response = await server.ExchangeAsync(Handshake + Request("/second"));
        Assert.StartsWith("HTTP/1.1 426", response, StringComparison.Ordinal);
        Assert.Equal(["GET /chat HTTP/1.1", "GET /second HTTP/1.1"], backend.Requests.Select(r => r.Line));
        Assert.Null(backend.Last.Header("Upgrade"));
    }

    [Theory]
    [InlineData("app.example", "", "200")]
    [InlineData("other.example", "", "502")]
    [InlineData("other.example", "proxy_ssl_name app.example;", "502")]
    [InlineData("other.example", "proxy_ssl_name other.example;", "200")]
    [InlineData("app.example", "UNTRUSTED", "502")]
    [InlineData("other.example", "proxy_ssl_verify off;", "200")]
    public async Task Checks_the_certificate(string name, string settings, string status)
    {
        using var files = new Certificates();
        using X509Certificate2 authority = Certificates.Authority("Test CA");
        using X509Certificate2 stranger = Certificates.Authority("Other CA");
        using X509Certificate2 issued = Certificates.Issue(authority, name);
        using X509Certificate2 usable = Certificates.Usable(issued);
        await using var backend = new Backend(certificate: usable);
        X509Certificate2 trusted = settings == "UNTRUSTED" ? stranger : authority;
        string file = Path.Combine(files.Root, "ca.pem");
        await File.WriteAllTextAsync(file, trusted.ExportCertificatePem());
        await using TestServer server = Start(
            $"location / {{ proxy_pass https://app.example; proxy_ssl_trusted_certificate \"{file.Replace('\\', '/')}\"; {(settings == "UNTRUSTED" ? "" : settings)} }}",
            $"upstream app.example {{ server {backend.Address}; }}");
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(status, Status(await server.ExchangeAsync(Request("/", "Content-Length: 40000\r\n", "POST", new string('x', 40_000)))));
        }

        if (status == "200")
        {
            Assert.Equal(1, backend.Connections);
            Assert.Equal(40_000, backend.Last.Body.Length);
        }
        else
        {
            Assert.Empty(backend.Requests);
            await TestServer.Eventually(() => server.ErrorLog.Contains("TLS handshake failed", StringComparison.Ordinal), server.ErrorLog);
        }
    }

    [Fact]
    public async Task Reads_the_proxy_protocol()
    {
        await using var backend = new Backend();
        await using TestServer server = new(
            $"location / {{ proxy_pass http://{backend.Address}; }} location /who {{ return 200 \"$remote_addr $realip_remote_addr $proxy_protocol_port\"; }}",
            "set_real_ip_from 127.0.0.1; real_ip_header proxy_protocol;", extra: [new ProxyFeature()], listenOptions: " proxy_protocol");
        Assert.Equal("203.0.113.9 127.0.0.1 4711", Body(await server.ExchangeAsync("PROXY TCP4 203.0.113.9 192.0.2.1 4711 80\r\n" + Request("/who"))));
        await server.ExchangeAsync("PROXY TCP4 203.0.113.9 192.0.2.1 4711 80\r\n" + Request("/"));
        Assert.Equal("203.0.113.9, 127.0.0.1", backend.Last.Header("X-Forwarded-For"));

        // Without the header there is no answer at all, so nobody can claim an address by leaving it out.
        Assert.DoesNotContain("HTTP/1.1", await server.ExchangeAsync(Request("/who")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Splits_the_proxy_protocol_from_the_request_anywhere()
    {
        await using TestServer server = new(
            "location /who { return 200 $remote_addr; }", "set_real_ip_from 127.0.0.1; real_ip_header proxy_protocol;", extra: [new ProxyFeature()], listenOptions: " proxy_protocol");
        string all = "PROXY TCP4 203.0.113.9 192.0.2.1 4711 80\r\n" + Request("/who");
        foreach (int split in (int[])[1, 5, 20, 41, 42, 43, 50])
        {
            using Client client = await server.ConnectAsync();
            await client.SendAsync(all[..split]);
            await Task.Delay(30);
            await client.SendAsync(all[split..]);
            Assert.Equal("203.0.113.9", Body(await client.ReadToEndAsync()));
        }
    }
}
