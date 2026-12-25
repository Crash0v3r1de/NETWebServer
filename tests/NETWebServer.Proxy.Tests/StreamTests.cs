using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Http.Features.Tests;

namespace NETWebServer.Proxy.Tests;

/// <summary>The TCP proxy with real connections.</summary>
public class StreamTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    /// <summary>Nobody listens there.</summary>
    private static string Closed()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener.LocalEndpoint.ToString()!;
    }

    private static async Task<string> ReadAsync(Socket socket, int length)
    {
        byte[] buffer = new byte[length];
        int have = 0;
        while (have < length && await socket.ReceiveAsync(buffer.AsMemory(have)).AsTask().WaitAsync(Patience) is > 0 and int count)
        {
            have += count;
        }

        return Encoding.Latin1.GetString(buffer, 0, have);
    }

    private static async Task<string> ReadToEndAsync(Socket socket)
    {
        try
        {
            return await ReadAsync(socket, 100_000);
        }
        catch (SocketException)
        {
            return "<reset>";
        }
    }

    private static async Task<string> AskAsync(Socket socket, string text, int length)
    {
        await socket.SendAsync(Encoding.Latin1.GetBytes(text));
        return await ReadAsync(socket, length);
    }

    [Fact]
    public async Task Passes_bytes_in_both_directions()
    {
        using var backend = new EchoBackend("hi ");
        await using var server = new StreamServer($"server {{ listen 127.0.0.1:0; proxy_pass {backend.Address}; }}");
        using (Socket client = await server.ConnectAsync())
        {
            Assert.Equal("hi ", await ReadAsync(client, 3));
            Assert.Equal("ABC", await AskAsync(client, "abc", 3));

            // Nothing is held while nobody says anything.
            for (int i = 0; i < 100 && server.Buffers.Rented > 0; i++)
            {
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }

            Assert.Equal(0, server.Buffers.Rented);
        }

        Assert.Equal([$"200|3|6|{backend.Address}|-|-|127.0.0.1"], await server.SessionsAsync(1));
    }

    [Fact]
    public async Task Passes_a_lot_of_data_unchanged()
    {
        byte[] data = RandomNumberGenerator.GetBytes(20_000_000);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var server = new StreamServer($"server {{ listen 127.0.0.1:0; proxy_pass {listener.LocalEndpoint}; }}");
        using Socket client = await server.ConnectAsync();
        using Socket behind = await listener.AcceptSocketAsync(TestContext.Current.CancellationToken);
        Task[] all = [SendAll(client), SendAll(behind), Check(client), Check(behind)];
        await Task.WhenAll(all).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        client.Close();
        Assert.StartsWith("200|20000000|20000000|", (await server.SessionsAsync(1))[0], StringComparison.Ordinal);

        async Task SendAll(Socket socket)
        {
            ReadOnlyMemory<byte> rest = data;
            while (!rest.IsEmpty)
            {
                rest = rest[await socket.SendAsync(rest[..Math.Min(rest.Length, 100_000)])..];
            }
        }

        async Task Check(Socket socket)
        {
            byte[] buffer = new byte[60_000];
            for (int have = 0; have < data.Length;)
            {
                int count = await socket.ReceiveAsync(buffer.AsMemory());
                Assert.True(count > 0 && buffer.AsSpan(0, count).SequenceEqual(data.AsSpan(have, count)), $"wrong after {have} bytes");
                have += count;
            }
        }
    }

    [Fact]
    public async Task The_end_of_one_side_ends_the_session_unless_half_close_is_on()
    {
        using var backend = new EchoBackend(goodbye: "bye");
        await using var server = new StreamServer(
            $"server {{ listen 127.0.0.1:0; proxy_pass {backend.Address}; }} server {{ listen 127.0.0.2:0; proxy_pass {backend.Address}; proxy_half_close on; }}");
        using Socket client = await server.ConnectAsync(1);
        Assert.Equal("A", await AskAsync(client, "a", 1));
        client.Shutdown(SocketShutdown.Send);
        Assert.Equal("bye", await ReadToEndAsync(client));
        using Socket other = await server.ConnectAsync();
        Assert.Equal("A", await AskAsync(other, "a", 1));
        other.Shutdown(SocketShutdown.Send);
        await ReadToEndAsync(other);
        Assert.All(await server.SessionsAsync(2), l => Assert.StartsWith("200|1|", l, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_silent_session_ends()
    {
        using var backend = new EchoBackend();
        await using var server = new StreamServer($"server {{ listen 127.0.0.1:0; proxy_pass {backend.Address}; proxy_timeout 400ms; }}");
        using Socket client = await server.ConnectAsync();
        for (int i = 0; i < 5; i++)
        {
            // Together longer than the limit.
            Assert.Equal("A", await AskAsync(client, "a", 1));
            await Task.Delay(150, TestContext.Current.CancellationToken);
        }

        Assert.Equal("", await ReadToEndAsync(client));
    }

    [Fact]
    public async Task Uses_another_server_if_one_does_not_answer()
    {
        using var backend = new EchoBackend();
        string closed = Closed();
        await using var server = new StreamServer($$"""
            upstream group { server {{closed}}; server {{backend.Address}} backup; }
            server { listen 127.0.0.1:0; proxy_pass group; }
            server { listen 127.0.0.2:0; proxy_pass {{closed}}; }
            server { listen 127.0.0.3:0; proxy_pass group; proxy_next_upstream off; }
            """);
        using Socket third = await server.ConnectAsync(2);
        Assert.Equal("", await ReadToEndAsync(third));
        using Socket second = await server.ConnectAsync(1);
        Assert.Equal("", await ReadToEndAsync(second));
        using Socket client = await server.ConnectAsync();
        Assert.Equal("A", await AskAsync(client, "a", 1));
        client.Close();
        string[] sessions = await server.SessionsAsync(3);
        Assert.Contains($"502|0|0|{closed}|-|-|127.0.0.1", sessions);
        Assert.Single(sessions, s => s.StartsWith("200|1|1|", StringComparison.Ordinal) && s.Contains(backend.Address, StringComparison.Ordinal));
        Assert.Contains($"cannot use server {closed}", server.ErrorLog, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Balances_by_a_key()
    {
        using var one = new EchoBackend("1");
        using var two = new EchoBackend("2");
        await using var server = new StreamServer($$"""
            upstream group { hash $remote_addr consistent; server {{one.Address}}; server {{two.Address}}; }
            upstream turns { server {{one.Address}}; server {{two.Address}}; }
            server { listen 127.0.0.1:0; proxy_pass group; }
            server { listen 127.0.0.2:0; proxy_pass turns; }
            """);
        Assert.Single(await Names(0));
        Assert.Equal(2, (await Names(1)).Count);

        async Task<HashSet<string>> Names(int listener)
        {
            var names = new HashSet<string>();
            for (int i = 0; i < 6; i++)
            {
                using Socket client = await server.ConnectAsync(listener);
                names.Add(await ReadAsync(client, 1));
            }

            return names;
        }
    }

    [Fact]
    public async Task Rules_and_limits_come_before_the_server()
    {
        using var backend = new EchoBackend("x");
        await using var server = new StreamServer($$"""
            limit_conn_zone $binary_remote_addr zone=c:1m;
            server { listen 127.0.0.1:0; proxy_pass {{backend.Address}}; deny 127.0.0.1; allow all; }
            server { listen 127.0.0.2:0; proxy_pass {{backend.Address}}; limit_conn c 1; }
            """);
        using Socket denied = await server.ConnectAsync();
        Assert.Equal("", await ReadToEndAsync(denied));
        Assert.StartsWith("403|0|0|-|", (await server.SessionsAsync(1))[0], StringComparison.Ordinal);
        using Socket first = await server.ConnectAsync(1);
        Assert.Equal("x", await ReadAsync(first, 1));
        using Socket second = await server.ConnectAsync(1);
        Assert.Equal("", await ReadToEndAsync(second));
        Assert.StartsWith("503|", (await server.SessionsAsync(2))[1], StringComparison.Ordinal);
        Assert.Equal(1, backend.Connections);
        first.Close();
        await server.SessionsAsync(3);
        using Socket third = await server.ConnectAsync(1);
        Assert.Equal("x", await ReadAsync(third, 1));
    }

    [Fact]
    public async Task The_address_of_the_client_goes_through()
    {
        using var backend = new EchoBackend();
        await using var server = new StreamServer($$"""
            proxy_protocol on;
            server { listen 127.0.0.1:0 proxy_protocol; proxy_pass {{backend.Address}}; set_real_ip_from 127.0.0.1; deny 192.0.2.9; }
            server { listen 127.0.0.2:0 proxy_protocol; proxy_pass {{backend.Address}}; set_real_ip_from 10.0.0.0/8; }
            """);
        using Socket client = await server.ConnectAsync();
        const string Line = "PROXY TCP4 192.0.2.1 198.51.100.7 5000 443\r\n";
        Assert.Equal((Line + "ABC").ToUpperInvariant(), await AskAsync(client, Line + "abc", Line.Length + 3));
        client.Close();
        Assert.EndsWith("|192.0.2.1", (await server.SessionsAsync(1))[0], StringComparison.Ordinal);

        using Socket denied = await server.ConnectAsync();
        Assert.Equal("", await AskAsync(denied, "PROXY TCP4 192.0.2.9 198.51.100.7 5000 443\r\n", 10));
        using Socket wrong = await server.ConnectAsync();
        // Not the start of an HTTP request: security software may hold that back until it is complete.
        await wrong.SendAsync("HELLO\r\n"u8.ToArray());
        await ReadToEndAsync(wrong);
        using Socket stranger = await server.ConnectAsync(1);
        await ReadToEndAsync(stranger);
        Assert.Equal(["400", "400", "403"], (await server.SessionsAsync(4))[1..].Select(l => l[..3]).Order());
        Assert.Equal(1, backend.Connections);
    }

    [Fact]
    public async Task Ends_tls_and_checks_certificates_on_both_sides()
    {
        using var files = new Certificates();
        using X509Certificate2 root = Certificates.Authority("Root");
        using X509Certificate2 certificate = Certificates.Issue(root, "db.example");
        using X509Certificate2 clientCertificate = Certificates.Usable(Certificates.Issue(root, "me", client: true));
        using X509Certificate2 inner = Certificates.Usable(certificate);
        files.Write("root", root);
        string names = files.Write("site", certificate);
        using var backend = new EchoBackend("tls ", async s =>
        {
            var tls = new SslStream(s);
            await tls.AuthenticateAsServerAsync(inner);
            return tls;
        });
        await using var server = new StreamServer($$"""
            proxy_ssl on; proxy_ssl_trusted_certificate {{files.Root}}/root.pem; {{names}}
            server { listen 127.0.0.1:0 ssl; ssl_alpn db other; proxy_pass {{backend.Address}}; proxy_ssl_name db.example; }
            server { listen 127.0.0.2:0 ssl; proxy_pass {{backend.Address}}; proxy_ssl_name other.example; }
            server { listen 127.0.0.3:0 ssl; proxy_pass {{backend.Address}}; proxy_ssl_name db.example; ssl_verify_client on; ssl_client_certificate {{files.Root}}/root.pem; }
            """);
        Assert.Equal("tls ABC", await Ask(0, new SslApplicationProtocol("other")));
        Assert.Equal("", await Ask(1));
        Assert.Contains("its certificate for \"other.example\" is not valid: it is for another name", server.ErrorLog, StringComparison.Ordinal);
        Assert.Equal("", await Ask(2));
        Assert.Equal("tls ABC", await Ask(2, certificate: clientCertificate));

        async Task<string> Ask(int listener, SslApplicationProtocol? alpn = null, X509Certificate2? certificate = null)
        {
            using var tls = new SslStream(new NetworkStream(await server.ConnectAsync(listener), ownsSocket: true));
            try
            {
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "db.example",
                    ApplicationProtocols = alpn is { } one ? [one] : null,
                    ClientCertificates = certificate is null ? null : [certificate],
                    LocalCertificateSelectionCallback = certificate is null ? null : (_, _, _, _, _) => certificate,
                    RemoteCertificateValidationCallback = (_, _, _, _) => true,
                });
                Assert.Equal(alpn ?? default, tls.NegotiatedApplicationProtocol);
                await tls.WriteAsync("abc"u8.ToArray());
                byte[] buffer = new byte[7];
                int count = await tls.ReadAtLeastAsync(buffer, 7, throwOnEndOfStream: false).AsTask().WaitAsync(Patience);
                return Encoding.ASCII.GetString(buffer, 0, count);
            }
            catch (Exception e) when (e is IOException or AuthenticationException)
            {
                return "";
            }
        }
    }

    [Fact]
    public async Task Finds_the_server_by_the_name_in_tls_without_reading_the_rest()
    {
        using X509Certificate2 root = Certificates.Authority("Root");
        using X509Certificate2 certificate = Certificates.Usable(Certificates.Issue(root, "a.example"));
        async Task<System.IO.Stream> Secure(NetworkStream s)
        {
            var tls = new SslStream(s);
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate, ApplicationProtocols = [new SslApplicationProtocol("h2")] });
            return tls;
        }

        using var first = new EchoBackend("first", Secure);
        using var second = new EchoBackend("other", Secure);
        using var plain = new EchoBackend("plain");
        await using var server = new StreamServer($$"""
            map $ssl_preread_server_name $by_name { hostnames; a.example first; *.b.example {{second.Address}}; }
            map $ssl_preread_protocol $target { "" plain; default $by_name; }
            upstream first { server {{first.Address}}; }
            upstream plain { server {{plain.Address}}; }
            server { listen 127.0.0.1:0; ssl_preread on; preread_timeout 500ms; proxy_pass $target; }
            """);
        Assert.Equal("first", await Ask("A.Example"));
        Assert.Equal("other", await Ask("x.b.example"));
        Assert.Equal("", await Ask("unknown.example"));
        using Socket ssh = await server.ConnectAsync();
        Assert.Equal("plainSSH-2.0", await AskAsync(ssh, "ssh-2.0", 12));
        ssh.Close();
        using Socket silent = await server.ConnectAsync();
        Assert.True(await ReadToEndAsync(silent) is "" or "<reset>");
        using Socket wrong = await server.ConnectAsync();
        await wrong.SendAsync(new byte[] { 0x16, 3, 1, 0, 0 });
        await ReadToEndAsync(wrong);
        string[] sessions = await server.SessionsAsync(6);
        Assert.Contains(sessions, s => s.EndsWith($"|{first.Address}|a.example|h2,http/1.1|127.0.0.1", StringComparison.Ordinal));
        Assert.Equal(["200", "200", "200", "400", "400", "502"], sessions.Select(s => s[..3]).Order());

        async Task<string> Ask(string name)
        {
            using var tls = new SslStream(new NetworkStream(await server.ConnectAsync(), ownsSocket: true));
            try
            {
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = name,
                    ApplicationProtocols = [SslApplicationProtocol.Http2, SslApplicationProtocol.Http11],
                    RemoteCertificateValidationCallback = (_, _, _, _) => true,
                });
                byte[] buffer = new byte[5];
                await tls.ReadExactlyAsync(buffer).AsTask().WaitAsync(Patience);
                return Encoding.ASCII.GetString(buffer);
            }
            catch (Exception e) when (e is IOException or AuthenticationException)
            {
                return "";
            }
        }
    }

    [Theory]
    [InlineData("server { listen 127.0.0.1:1; }", "needs \"proxy_pass\"")]
    [InlineData("server { proxy_pass 127.0.0.1:1; }", "needs \"listen\"")]
    [InlineData("server { listen 127.0.0.1; proxy_pass 127.0.0.1:1; }", "needs a port")]
    [InlineData("server { listen 1 udp; proxy_pass 127.0.0.1:1; }", "UDP is not supported")]
    [InlineData("server { listen 1; proxy_pass nobody; }", "there is no upstream \"nobody\"")]
    [InlineData("server { listen 1; proxy_pass http://a:1; }", "is not an address")]
    [InlineData("server { listen 1; proxy_pass a:1; } server { listen 1; proxy_pass a:1; }", "already used")]
    [InlineData("server { listen 1 ssl; proxy_pass a:1; }", "needs \"ssl_certificate\"")]
    [InlineData("server { listen 1 proxy_protocol; proxy_pass a:1; }", "needs \"set_real_ip_from\"")]
    [InlineData("server { listen 1; proxy_pass $nothing; }", "unknown variable \"$nothing\"")]
    [InlineData("map $a $b { default 1; } map $b $a { default 1; } server { listen 1; proxy_pass $a; }", "depends on itself")]
    [InlineData("map $remote_addr $b { ~x 1; } server { listen 1; proxy_pass $b; }", "regular expressions")]
    [InlineData("upstream g { server a; } server { listen 1; proxy_pass g; }", "needs a port")]
    [InlineData("upstream g { server a:1; sticky cookie x; } server { listen 1; proxy_pass g; }", "\"sticky\" is not allowed in \"stream/upstream\"")]
    [InlineData("upstream g { server a:1; health_check type=grpc; } server { listen 1; proxy_pass g; }", "\"tcp\" or \"http\"")]
    [InlineData("server { listen 1; proxy_pass a:1; limit_conn x 1; }", "no limit_conn_zone")]
    [InlineData("server { listen 1; location / { } }", "\"location\"")]
    public void Explains_what_is_wrong(string settings, string message)
    {
        var problems = new List<ConfigProblem>();
        using IDisposable? built = StreamServer.Build(settings, problems);
        Assert.Contains(problems, p => p.Message.Contains(message, StringComparison.Ordinal));
    }
}
