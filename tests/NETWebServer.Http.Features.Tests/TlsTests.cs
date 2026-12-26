using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using NETWebServer.Core;
using NETWebServer.Http.Server.Tests;
using NETWebServer.Http.StaticFiles;
using NETWebServer.Net;
using NETWebServer.Net.Tls;
using NETWebServer.Platform;

namespace NETWebServer.Http.Features.Tests;

public sealed class TlsTests : IDisposable
{
    private readonly Certificates _files = new();
    private readonly X509Certificate2 _authority = Certificates.Authority("Test CA");

    public void Dispose()
    {
        _authority.Dispose();
        _files.Dispose();
    }

    private string Certificate(string name)
    {
        using X509Certificate2 certificate = Certificates.Issue(_authority, name);
        return _files.Write(name, certificate, _authority);
    }

    /// <summary>The first server answers for one.example, and further ones can follow in <paramref name="more"/>.</summary>
    private TestServer Start(string settings = "", string more = "", string? certificate = null) => new(
        $"{certificate ?? Certificate("one.example")} server_name one.example; {settings} location /who {{ return 200 \"one $scheme $https $ssl_protocol $ssl_server_name\"; }} location /big {{ root DIR; }}",
        more, extra: [new StaticFilesFeature()], ssl: true);

    private static async Task<SslStream> Connect(TestServer server, string? name, Action<SslClientAuthenticationOptions>? change = null)
    {
        var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(server.Listener!.Address);
        var stream = new SslStream(client.GetStream());
        var options = new SslClientAuthenticationOptions
        {
            TargetHost = name ?? "",
            RemoteCertificateValidationCallback = (_, _, _, _) => true,
        };
        change?.Invoke(options);
        await stream.AuthenticateAsClientAsync(options).WaitAsync(TimeSpan.FromSeconds(20));
        return stream;
    }

    private static async Task<string> Get(SslStream stream, string host, string target = "/who", bool close = true)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET {target} HTTP/1.1\r\nHost: {host}\r\n{(close ? "Connection: close\r\n" : "")}\r\n"));
        if (close)
        {
            using var reader = new StreamReader(stream, Encoding.Latin1);
            return await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(20));
        }

        byte[] buffer = new byte[4096];
        return Encoding.Latin1.GetString(buffer, 0, await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(20)));
    }

    private static string Body(string response) => response[(response.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];

    private static string NameOf(SslStream stream) => ((X509Certificate2)stream.RemoteCertificate!).GetNameInfo(X509NameType.SimpleName, false);

    [Fact]
    public async Task Waiting_connections_keep_no_buffers_in_openssl()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Only Linux uses OpenSSL.");
        await using TestServer server = Start();
        Assert.True(OpenSslSettings.Apply());
        using SslStream stream = await Connect(server, "one.example");

        // .NET made the context of this connection, and the option is set in it.
        Assert.True(OpenSslSettings.SmallTlsContexts > 0);
    }

    [Theory]
    [InlineData(SslProtocols.Tls13, TlsCipherSuite.TLS_CHACHA20_POLY1305_SHA256, TlsCipherSuite.TLS_AES_256_GCM_SHA384)]
    [InlineData(SslProtocols.Tls13, TlsCipherSuite.TLS_AES_128_GCM_SHA256, TlsCipherSuite.TLS_AES_256_GCM_SHA384)]
    [InlineData(SslProtocols.Tls13, TlsCipherSuite.TLS_AES_256_GCM_SHA384, TlsCipherSuite.TLS_CHACHA20_POLY1305_SHA256)]
    [InlineData(SslProtocols.Tls12, TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256, TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384)]
    public async Task The_client_chooses_the_cipher(SslProtocols protocol, TlsCipherSuite first, TlsCipherSuite second)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Windows decides about ciphers for the whole computer.");
        await using TestServer server = Start();
        using SslStream stream = await Connect(server, "one.example", o => Offer(o, protocol, first, second));
        Assert.Equal(first, stream.NegotiatedCipherSuite);
        Assert.StartsWith("one https on", Body(await Get(stream, "one.example")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_client_that_prefers_an_old_cipher_gets_a_better_one()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Windows decides about ciphers for the whole computer.");
        await using TestServer server = Start();
        using SslStream stream = await Connect(server, "one.example", o => Offer(
            o, SslProtocols.Tls12, TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_CBC_SHA256, TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256));
        Assert.Equal(TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256, stream.NegotiatedCipherSuite);
    }

    [Theory]
    [InlineData("1301 1302 1303 C02B C02F C013 009C 002F", true)]
    [InlineData("1A1A 1301 00FF C02F C013 5600 FAFA", true)]
    [InlineData("C013 1301", false)]
    [InlineData("C02B C023 C02F", false)]
    [InlineData("009C C02F", false)]
    [InlineData("C013", true)]
    [InlineData("", true)]
    public void Only_a_list_with_the_strong_ciphers_first_may_decide(string ciphers, bool isSafe) =>
        Assert.Equal(isSafe, OpenSslSettings.IsOrderSafe(Convert.FromHexString(ciphers.Replace(" ", "", StringComparison.Ordinal))));

    private static void Offer(SslClientAuthenticationOptions options, SslProtocols protocol, params TlsCipherSuite[] ciphers)
    {
        if (OperatingSystem.IsLinux())
        {
            options.EnabledSslProtocols = protocol;
            options.CipherSuitesPolicy = new CipherSuitesPolicy(ciphers);
        }
    }

    [Theory]
    [InlineData(SslProtocols.Tls12, "TLSv1.2")]
    [InlineData(SslProtocols.Tls13, "TLSv1.3")]
    public async Task Serves_requests_over_tls(SslProtocols protocol, string name)
    {
        Assert.SkipWhen(protocol == SslProtocols.Tls13 && !SystemInfo.HasTls13, "This version of Windows has no TLS 1.3.");
        await using TestServer server = Start();
        using SslStream stream = await Connect(server, "One.Example", o => o.EnabledSslProtocols = protocol);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal($"one https on {name} one.example", Body(await Get(stream, "one.example", close: false)));
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        Assert.StartsWith("HTTP/1.1 200", await Get(stream, "one.example"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sends_large_files_whole()
    {
        await using TestServer server = Start();
        byte[] content = new byte[3_000_000];
        new Random(1).NextBytes(content);
        await File.WriteAllBytesAsync(Path.Combine(server.Folder, "big"), content, TestContext.Current.CancellationToken);
        using SslStream stream = await Connect(server, "one.example");
        Assert.Equal(content, Encoding.Latin1.GetBytes(Body(await Get(stream, "one.example", "/big"))));
        await TestServer.Eventually(() => server.AccessLog.Contains("|200|3000000|", StringComparison.Ordinal), server.AccessLog);
    }

    /// <summary>Without protection this breaks the memory of OpenSSL and ends the process, for example when a WebSocket closes.</summary>
    [Fact]
    public async Task Sending_can_end_while_data_arrives()
    {
        Certificate("one.example");
        using TlsServer settings = TlsServer.Create(new TlsServerSettings { CertificateFile = _files.Root + "/one.example.pem", KeyFile = _files.Root + "/one.example.key" });
        var endpoint = new TlsEndpoint(_ => settings, new HandshakeGate(64), new MemoryBudget(1L << 30));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        for (int round = 0; round < 40; round++)
        {
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => OneAsync())).WaitAsync(TimeSpan.FromSeconds(30));
        }

        async Task OneAsync()
        {
            using var client = new TcpClient { NoDelay = true };
            Task connecting = client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
            using var transport = new TlsTransport(new SocketTransport(await listener.AcceptSocketAsync()), endpoint);
            transport.AllowBothDirections();
            await connecting;
            using var stream = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
            Task<OpenResult> opening = transport.OpenAsync().AsTask();
            await stream.AuthenticateAsClientAsync("one.example");
            Assert.True((await opening).Ok);

            long received = 0;
            Task reading = Task.Run(async () =>
            {
                byte[] buffer = new byte[16 * 1024];
                while (await transport.ReceiveAsync(buffer) is { Ok: true, Bytes: > 0 } result)
                {
                    Interlocked.Add(ref received, result.Bytes);
                }
            });
            Task writing = Task.Run(async () =>
            {
                byte[] data = new byte[1000];
                for (int i = 0; i < 1000; i++)
                {
                    await stream.WriteAsync(data);
                }
            });
            while (Volatile.Read(ref received) == 0)
            {
                await Task.Yield();
            }

            await transport.ShutdownSendAsync();
            Assert.Equal(0, await stream.ReadAsync(new byte[1]));
            await writing;

            // SslStream itself needs this order: only when nobody reads any more.
            await stream.ShutdownAsync();
            client.Client.Shutdown(SocketShutdown.Send);
            await reading;
            Assert.Equal(1_000_000, received);
        }
    }

    [Fact]
    public async Task The_name_chooses_the_certificate()
    {
        string two = Certificate("two.example");
        await using TestServer server = Start(more: $"server {{ listen 127.0.0.1:0 ssl; {two} server_name two.example *.two.example; location / {{ return 200 two; }} }}");
        foreach ((string? asked, string expected) in ((string?, string)[])[("one.example", "one.example"), ("two.example", "two.example"), ("a.two.example", "two.example"), ("three.example", "one.example"), (null, "one.example")])
        {
            using SslStream stream = await Connect(server, asked);
            Assert.Equal(expected, NameOf(stream));
        }

        // Without client certificates the Host header may name another server, as in nginx.
        using SslStream other = await Connect(server, "one.example");
        Assert.Equal("two", Body(await Get(other, "two.example")));
    }

    [Fact]
    public async Task A_server_can_refuse_unknown_names()
    {
        string two = Certificate("two.example");
        await using TestServer server = Start("ssl_reject_handshake on;", $"server {{ listen 127.0.0.1:0 ssl; {two} server_name two.example; location / {{ return 200 two; }} }}");
        await Assert.ThrowsAnyAsync<Exception>(() => Connect(server, "one.example"));
        using SslStream stream = await Connect(server, "two.example");
        Assert.Equal("two", Body(await Get(stream, "two.example")));
        await TestServer.Eventually(() => server.ErrorLog.Contains("TLS handshake failed", StringComparison.Ordinal), server.ErrorLog);
    }

    [Theory]
    [InlineData("on", "none", "400")]
    [InlineData("on", "good", "200")]
    [InlineData("on", "stranger", "400")]
    [InlineData("on", "expired", "400")]
    [InlineData("on", "server", "400")]
    [InlineData("optional", "none", "200")]
    [InlineData("optional", "good", "200")]
    [InlineData("optional", "stranger", "400")]
    [InlineData("optional_no_ca", "stranger", "200")]
    public async Task Client_certificates_are_checked(string mode, string kind, string status)
    {
        _files.Write("ca", _authority);
        using X509Certificate2 stranger = Certificates.Authority("Test CA");
        using X509Certificate2 issued = kind switch
        {
            "stranger" => Certificates.Issue(stranger, "client", client: true),
            "expired" => Certificates.Issue(_authority, "client", client: true, days: 0),
            "server" => Certificates.Issue(_authority, "client"),
            _ => Certificates.Issue(_authority, "client", client: true),
        };
        using X509Certificate2 own = Certificates.Usable(issued);
        await using TestServer server = Start($"ssl_verify_client {mode}; ssl_client_certificate {_files.Root}/ca.pem; location /me {{ return 200 \"$ssl_client_verify $ssl_client_s_dn\"; }}");
        for (int i = 0; i < 2; i++)
        {
            using SslStream stream = await Connect(server, "one.example", o => o.LocalCertificateSelectionCallback = (_, _, _, _, _) => kind == "none" ? null! : own);
            string response = await Get(stream, "one.example", "/me");
            Assert.Equal(status, response[9..12]);
            if (status == "200")
            {
                Assert.Equal(kind switch { "none" => "NONE ", "good" => "SUCCESS CN=client", _ => "FAILED:not checked CN=client" }, Body(response));
            }
        }
    }

    [Fact]
    public async Task A_certificate_for_one_server_does_not_open_another()
    {
        _files.Write("ca", _authority);
        string two = Certificate("two.example");
        await using TestServer server = Start(
            more: $"server {{ listen 127.0.0.1:0 ssl; {two} server_name two.example; ssl_verify_client on; ssl_client_certificate {_files.Root}/ca.pem; location / {{ return 200 secret; }} }}");
        using (SslStream stream = await Connect(server, "one.example"))
        {
            string response = await Get(stream, "two.example");
            Assert.Equal("421", response[9..12]);
            Assert.DoesNotContain("secret", response, StringComparison.Ordinal);
        }

        using X509Certificate2 issued = Certificates.Issue(_authority, "client", client: true);
        using X509Certificate2 own = Certificates.Usable(issued);
        using SslStream allowed = await Connect(server, "two.example", o => o.LocalCertificateSelectionCallback = (_, _, _, _, _) => own);
        Assert.Equal("secret", Body(await Get(allowed, "two.example")));
    }

    [Fact]
    public async Task Clients_that_never_finish_a_handshake_cost_little()
    {
        await using TestServer server = Start("client_header_timeout 1s;");
        var sockets = new List<TcpClient>();
        for (int i = 0; i < 20; i++)
        {
            var client = new TcpClient();
            await client.ConnectAsync(server.Listener!.Address, TestContext.Current.CancellationToken);
            sockets.Add(client);
            if (i % 2 == 0)
            {
                // The start of a client hello.
                await client.GetStream().WriteAsync(new byte[] { 0x16, 3, 1, 1, 0, 1, 0 }, TestContext.Current.CancellationToken);
            }
        }

        await TestServer.Eventually(() => server.Services.Handshakes.Count == 10, "only clients that sent something may use memory");
        await TestServer.Eventually(() => server.Connections.Count == 0, "the timeout does not work");
        Assert.Equal(0, server.Budget.UsedBy(MemoryUse.Tls));
        Assert.Equal(0, server.Services.Handshakes.Count);
        sockets.ForEach(s => s.Dispose());
    }

    [Fact]
    public async Task Garbage_and_plain_http_only_end_their_own_connection()
    {
        await using TestServer server = Start();
        foreach (byte[] data in (byte[][])["GET / HTTP/1.1\r\nHost: a\r\n\r\n"u8.ToArray(), new byte[500], [0x16, 3, 1, 0xFF, 0xFF, .. new byte[70000]], [0x15, 3, 3, 0, 2, 2, 40]])
        {
            using var client = new TcpClient();
            await client.ConnectAsync(server.Listener!.Address, TestContext.Current.CancellationToken);
            NetworkStream stream = client.GetStream();
            try
            {
                await stream.WriteAsync(data, TestContext.Current.CancellationToken);
                client.Client.Shutdown(SocketShutdown.Send);
                byte[] buffer = new byte[1000];
                while (await stream.ReadAsync(buffer, TestContext.Current.CancellationToken) > 0)
                {
                }
            }
            catch (Exception e) when (e is IOException or SocketException)
            {
                // Closing with a reset is fine too.
            }
        }

        using SslStream good = await Connect(server, "one.example");
        Assert.StartsWith("HTTP/1.1 200", await Get(good, "one.example"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_full_gate_ends_the_oldest_handshake()
    {
        await using TestServer server = Start();
        int max = Math.Clamp(Environment.ProcessorCount * 64, 256, 4096);
        var sockets = new List<TcpClient>();
        for (int i = 0; i < max; i++)
        {
            var client = new TcpClient();
            await client.ConnectAsync(server.Listener!.Address, TestContext.Current.CancellationToken);
            await client.GetStream().WriteAsync(new byte[] { 0x16, 3, 1, 1, 0, 1, 0 }, TestContext.Current.CancellationToken);
            sockets.Add(client);
        }

        await TestServer.Eventually(() => server.Services.Handshakes.Count == max, "the gate is not full");
        using SslStream stream = await Connect(server, "one.example");
        Assert.StartsWith("HTTP/1.1 200", await Get(stream, "one.example"), StringComparison.Ordinal);
        Assert.Equal(1, server.Services.Handshakes.Ended);
        sockets.ForEach(s => s.Dispose());
        await TestServer.Eventually(() => server.Connections.Count == 0, "connections stay open");
    }

    [Fact]
    public void Unusable_files_are_explained()
    {
        using X509Certificate2 good = Certificates.Issue(_authority, "good");
        using X509Certificate2 other = Certificates.Issue(_authority, "other");
        using X509Certificate2 weak = Certificates.Issue(_authority, "weak", rsaBits: 1024);
        _files.Write("good", good);
        _files.Write("other", other);
        _files.Write("weak", weak);
        File.WriteAllText(_files.Root + "/empty.pem", "");
        File.WriteAllText(_files.Root + "/locked.key", "-----BEGIN ENCRYPTED PRIVATE KEY-----\nAAAA\n-----END ENCRYPTED PRIVATE KEY-----");
        string Problem(string certificate, string key) => Assert.Throws<TlsConfigurationException>(() => TlsServer.Create(
            new TlsServerSettings { CertificateFile = $"{_files.Root}/{certificate}.pem", KeyFile = $"{_files.Root}/{key}.key" })).Message;
        Assert.Contains("does not belong", Problem("good", "other"), StringComparison.Ordinal);
        Assert.Contains("1024 bits", Problem("weak", "weak"), StringComparison.Ordinal);
        Assert.Contains("no certificate", Problem("empty", "good"), StringComparison.Ordinal);
        Assert.Contains("password", Problem("good", "locked"), StringComparison.Ordinal);
        Assert.Contains("cannot read", Problem("good", "missing"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ec", "pkcs8")]
    [InlineData("rsa", "pkcs8")]
    [InlineData("rsa", "plain")]
    [InlineData("ec", "plain")]
    [InlineData("rsa", "one file")]
    [InlineData("rsa", "AES-256-CBC")]
    [InlineData("ec", "AES-128-CBC")]
    [InlineData("rsa", "DES-EDE3-CBC")]
    public async Task Every_usual_form_of_a_key_is_read(string kind, string form)
    {
        using X509Certificate2 certificate = Certificates.Issue(_authority, "one.example", rsaBits: kind == "rsa" ? 2048 : 0);
        string directives = _files.Write("one", certificate, _authority);
        using RSA? rsa = certificate.GetRSAPrivateKey();
        using ECDsa? ec = certificate.GetECDsaPrivateKey();
        string file = _files.Root + "/one.key";
        string old = rsa?.ExportRSAPrivateKeyPem() ?? "-----BEGIN EC PARAMETERS-----\nBggqhkjOPQMBBw==\n-----END EC PARAMETERS-----\n" + ec!.ExportECPrivateKeyPem();
        switch (form)
        {
            case "pkcs8":
                File.WriteAllText(file, ((AsymmetricAlgorithm?)rsa ?? ec!).ExportEncryptedPkcs8PrivateKeyPem("right wörd", new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 2048)));
                break;
            case "plain":
                File.WriteAllText(file, "\uFEFF" + old.ReplaceLineEndings("\r\n"));
                break;
            case "one file":
                File.AppendAllText(file, "\n" + File.ReadAllText(_files.Root + "/one.pem"));
                File.Copy(file, _files.Root + "/one.pem", overwrite: true);
                directives = directives.Replace("one.key", "one.pem", StringComparison.Ordinal);
                break;
            default:
                File.WriteAllText(file, Certificates.ProtectAsOldOpenSsl(old, form, "right wörd"));
                break;
        }

        _files.WriteSecret("passwords", "wrong\r\n\r\nright wörd\r\n");
        await using TestServer server = Start($"ssl_password_file {_files.Root}/passwords;", certificate: directives);
        using SslStream stream = await Connect(server, "one.example");
        Assert.Equal("one.example", NameOf(stream));
    }

    [Fact]
    public async Task Clients_get_the_chain_from_the_certificate_file_and_nothing_from_the_trusted_one()
    {
        using X509Certificate2 middle = Certificates.Authority("Test middle " + Guid.NewGuid().ToString("N"), _authority);
        _files.Write("ca", _authority);
        _files.Write("middle", middle);
        try
        {
            foreach (bool isChainGiven in (bool[])[false, true])
            {
                using X509Certificate2 certificate = Certificates.Issue(middle, "one.example");
                string directives = isChainGiven ? _files.Write("one", certificate, middle, _authority) : _files.Write("one", certificate);
                await using TestServer server = Start($"ssl_trusted_certificate {_files.Root}/{(isChainGiven ? "ca" : "middle")}.pem;", certificate: directives);
                List<string> sent = [];
                using SslStream stream = await Connect(server, "one.example", o => o.RemoteCertificateValidationCallback = (_, _, chain, _) =>
                {
                    sent.AddRange(chain!.ChainPolicy.ExtraStore.Select(c => c.Thumbprint));
                    return true;
                });
                Assert.True(isChainGiven == sent.Contains(middle.Thumbprint), $"{isChainGiven}: {sent.Count} sent");
            }
        }
        finally
        {
            Certificates.Forget(middle);
        }
    }

    [Theory]
    [InlineData("ssl_trusted_certificate ROOT/ca.pem;", true)]
    [InlineData("ssl_client_certificate ROOT/other.pem; ssl_trusted_certificate ROOT/ca.pem;", true)]
    [InlineData("ssl_client_certificate ROOT/other.pem;", false)]
    public async Task Trusted_certificates_can_check_clients(string settings, bool isGood)
    {
        using X509Certificate2 other = Certificates.Authority("Other CA");
        _files.Write("ca", _authority);
        _files.Write("other", other);
        using X509Certificate2 issued = Certificates.Issue(_authority, "client", client: true);
        using X509Certificate2 own = Certificates.Usable(issued);
        await using TestServer server = Start("ssl_verify_client on; " + settings.Replace("ROOT", _files.Root, StringComparison.Ordinal));
        using SslStream stream = await Connect(server, "one.example", o => o.LocalCertificateSelectionCallback = (_, _, _, _, _) => own);
        Assert.Equal(isGood ? "200" : "400", (await Get(stream, "one.example"))[9..12]);
    }

    [Fact]
    public void A_wrong_password_is_explained_without_showing_it()
    {
        using X509Certificate2 certificate = Certificates.Issue(_authority, "one", rsaBits: 2048);
        using RSA rsa = certificate.GetRSAPrivateKey()!;
        _files.Write("one", certificate);
        _files.WriteSecret("passwords", "wrong");
        foreach (string key in (string[])[
            rsa.ExportEncryptedPkcs8PrivateKeyPem("right", new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 2048)),
            Certificates.ProtectAsOldOpenSsl(rsa.ExportRSAPrivateKeyPem(), "AES-256-CBC", "right"),
            "-----BEGIN RSA PRIVATE KEY-----\nProc-Type: 4,ENCRYPTED\n"])
        {
            _files.WriteSecret("one.key", key);
            string message = Assert.Throws<TlsConfigurationException>(() => TlsServer.Create(new TlsServerSettings
            {
                CertificateFile = _files.Root + "/one.pem", KeyFile = _files.Root + "/one.key", PasswordFile = _files.Root + "/passwords",
            })).Message;
            Assert.Contains("no password in", message, StringComparison.Ordinal);
            Assert.DoesNotContain("wrong", message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("key")]
    [InlineData("password file")]
    public void Secrets_that_every_account_can_read_are_refused(string kind)
    {
        string directives = Certificate("open.example");
        _files.WriteSecret("passwords", "secret");
        directives += $" ssl_password_file {_files.Root}/passwords;";
        string path = kind == "key" ? $"{_files.Root}/open.example.key" : $"{_files.Root}/passwords";
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.OtherRead);
            AssertIsRefused();
            return;
        }

        var file = new FileInfo(path);
        FileSecurity before = file.GetAccessControl();
        foreach (string group in (string[])["S-1-1-0", "S-1-5-32-545", "S-1-5-11", "S-1-5-4"])
        {
            FileSecurity open = file.GetAccessControl();
            var rule = new FileSystemAccessRule(new SecurityIdentifier(group), FileSystemRights.Read, AccessControlType.Allow);
            open.AddAccessRule(rule);
            file.SetAccessControl(open);
            AssertIsRefused();
            open.RemoveAccessRule(rule);
            file.SetAccessControl(open);
        }

        Assert.False(KeyFile.IsReadableByAll(path), before.GetSecurityDescriptorSddlForm(AccessControlSections.Access));

        void AssertIsRefused()
        {
            Exception e = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => Start(certificate: directives));
            Assert.Contains("every account on this computer can read", e.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("ssl_protocols TLSv1.1 TLSv1.2;")]
    [InlineData("ssl_verify_client on;")]
    [InlineData("ssl_verify_client maybe;")]
    [InlineData("ssl_verify_depth 0;")]
    [InlineData("ssl_client_certificate missing.pem; ssl_verify_client on;")]
    [InlineData("ssl_trusted_certificate missing.pem;")]
    [InlineData("ssl_password_file missing;")]
    public void Mistakes_are_found_when_the_configuration_loads(string settings) =>
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => Start(settings));
}
