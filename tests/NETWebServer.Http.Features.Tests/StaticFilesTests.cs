using System.IO.Compression;
using System.Text;
using NETWebServer.Http.Compression;
using NETWebServer.Http.Server.Tests;
using NETWebServer.Http.StaticFiles;

namespace NETWebServer.Http.Features.Tests;

public class StaticFilesTests
{
    internal const string Site = "root DIR/site;";

    internal static TestServer Start(string settings = Site, string http = "", bool keepAccessLog = true)
    {
        var server = new TestServer(settings, http, keepAccessLog: keepAccessLog, extra: [new StaticFilesFeature(), new CompressionFeature()]);
        void Write(string name, string text)
        {
            string path = Path.Combine(server.Folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        Write("site/index.html", "home");
        Write("site/a b.txt", "space");
        Write("site/é.txt", "accent");
        Write("site/empty.txt", "");
        Write("site/noending", "plain");
        Write("site/.git/config", "SECRET");
        Write("site/.env", "SECRET");
        Write("site/.well-known/x", "known");
        Write("site/Admin Files Long/secret.txt", "SECRET");
        Write("site/dir/index.html", "dir index");
        Write("site/list/b.txt", "bb");
        Write("site/list/<x>.txt".Replace("<x>", OperatingSystem.IsWindows() ? "&x" : "<x>", StringComparison.Ordinal), "x");
        Write("site/list/sub/f", "");
        Write("site/big.bin", string.Concat(Enumerable.Range(0, 30_000).Select(i => $"{i:00000}\n")));
        Write("site/page.html", string.Concat(Enumerable.Repeat("<p>text</p>\n", 500)));
        Write("site/app.js", "plain script");
        using (var gzip = new GZipStream(File.Create(Path.Combine(server.Folder, "site/app.js.gz")), CompressionMode.Compress))
        {
            gzip.Write("gzip script"u8);
        }

        using (var brotli = new BrotliStream(File.Create(Path.Combine(server.Folder, "site/app.js.br")), CompressionMode.Compress))
        {
            brotli.Write("brotli script"u8);
        }

        Write("outside/secret.txt", "SECRET");
        Write("site-other/secret.txt", "SECRET");
        return server;
    }

    private static Task<string> Get(TestServer server, string target, string headers = "", string method = "GET") =>
        server.ExchangeAsync($"{method} {target} HTTP/1.1\r\nHost: h\r\nConnection: close\r\n{headers}\r\n");

    private static string Body(string response) => response[(response.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];

    [Fact]
    public async Task Serves_files_with_their_headers()
    {
        await using TestServer server = Start();
        string response = await Get(server, "/");
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", response, StringComparison.Ordinal);
        Assert.Contains("\r\nContent-Type: text/html\r\nContent-Length: 4\r\n", response, StringComparison.Ordinal);
        Assert.Contains("\r\nLast-Modified: ", response, StringComparison.Ordinal);
        Assert.Contains("\r\nETag: \"", response, StringComparison.Ordinal);
        Assert.Contains("\r\nAccept-Ranges: bytes\r\n", response, StringComparison.Ordinal);
        Assert.Equal("home", Body(response));
        Assert.Equal("space", Body(await Get(server, "/a%20b.txt")));
        Assert.Equal("accent", Body(await Get(server, "/%C3%A9.txt")));
        Assert.Equal("", Body(await Get(server, "/empty.txt")));
        Assert.Equal("known", Body(await Get(server, "/.well-known/x")));
        Assert.Contains("Content-Type: text/plain\r\n", await Get(server, "/noending"), StringComparison.Ordinal);
        Assert.Equal("dir index", Body(await Get(server, "/dir/")));
        Assert.Contains("\r\nLocation: /dir/?q=1\r\n", await Get(server, "/dir?q=1"), StringComparison.Ordinal);
        string head = await Get(server, "/", method: "HEAD");
        Assert.Contains("Content-Length: 4\r\n", head, StringComparison.Ordinal);
        Assert.Equal("", Body(head));
        Assert.Equal(await File.ReadAllTextAsync(Path.Combine(server.Folder, "site/big.bin")), Body(await Get(server, "/big.bin")));
    }

    [Theory]
    [InlineData("/missing", 404)]
    [InlineData("/index.html/", 404)]
    [InlineData("/index.html/x", 404)]
    [InlineData("/list/", 403)]
    [InlineData("/.env", 404)]
    [InlineData("/.git/config", 404)]
    [InlineData("/%2egit/config", 404)]
    [InlineData("/../outside/secret.txt", 400)]
    [InlineData("/%2e%2e/outside/secret.txt", 400)]
    [InlineData("/dir/%2e%2e%2f%2e%2e%2foutside/secret.txt", 400)]
    [InlineData("/..%5coutside%5csecret.txt", 404)]
    [InlineData("/dir%5c..%5c..%5coutside%5csecret.txt", 404)]
    [InlineData("/%5c%5c127.0.0.1%5cc$%5cwindows%5cwin.ini", 404)]
    [InlineData("/C:/Windows/win.ini", 404)]
    [InlineData("/index.html%00.txt", 400)]
    [InlineData("/index.html::$DATA", 404)]
    [InlineData("/index.html.", 404)]
    [InlineData("/index.html%20", 404)]
    [InlineData("/INDEX.HTML", 404)]
    [InlineData("/ADMINF~1/secret.txt", 404)]
    [InlineData("/admin%20files%20long/secret.txt", 404)]
    [InlineData("/CON", 404)]
    [InlineData("/NUL.txt", 404)]
    [InlineData("/dir/COM1", 404)]
    [InlineData("/%ff%fe", 404)]
    [InlineData("/%c0%ae%c0%ae/outside/secret.txt", 404)]
    [InlineData("/%ef%bc%8e%ef%bc%8e/outside/secret.txt", 404)]
    [InlineData("/link-out/secret.txt", 404)]
    [InlineData("/link-file", 404)]
    [InlineData("/link-in/index.html", 200)]
    [InlineData("/LINK-IN/index.html", 404)]
    [InlineData("/link-in/INDEX.html", 404)]
    public async Task Reaches_nothing_but_the_site(string target, int status)
    {
        await using TestServer server = Start();
        string site = Path.Combine(server.Folder, "site");
        if (target.Contains("link", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(site, "link-out"), Path.Combine(server.Folder, "outside"));
                Directory.CreateSymbolicLink(Path.Combine(site, "link-in"), Path.Combine(site, "dir"));
                File.CreateSymbolicLink(Path.Combine(site, "link-file"), Path.Combine(server.Folder, "outside", "secret.txt"));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Assert.Skip("This account may not create symbolic links.");
            }
        }

        string response = await Get(server, target);
        Assert.StartsWith($"HTTP/1.1 {status} ", response, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET", response, StringComparison.Ordinal);
        Assert.DoesNotContain(server.Folder, response, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Alias_cannot_be_left_and_a_root_may_be_a_link()
    {
        // The mistake itself is refused; this location is written so that it is accepted.
        await using TestServer server = Start("location /files { alias DIR/site; } location ~ ^/pick/(.+)$ { alias DIR/site/$1; } location = /one { alias DIR/site/dir/index.html; }");
        Assert.Equal("home", Body(await Get(server, "/files/index.html")));
        Assert.StartsWith("HTTP/1.1 404", await Get(server, "/files-other/secret.txt"), StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 404", await Get(server, "/files../outside/secret.txt"), StringComparison.Ordinal);
        Assert.Equal("dir index", Body(await Get(server, "/pick/dir/index.html")));
        Assert.StartsWith("HTTP/1.1 404", await Get(server, "/pick/.env"), StringComparison.Ordinal);
        Assert.Equal("dir index", Body(await Get(server, "/one")));
    }

    [Theory]
    [InlineData("Range: bytes=6-11", "206", "00001\n")]
    [InlineData("Range: bytes=-6", "206", "29999\n")]
    [InlineData("Range: bytes=60000-", "206", null)]
    [InlineData("Range: bytes=999999-", "416", null)]
    [InlineData("If-None-Match: *", "304", "")]
    [InlineData("If-Modified-Since: Fri, 01 Jan 2100 00:00:00 GMT", "304", "")]
    [InlineData("If-Match: \"x\"", "412", null)]
    public async Task Answers_conditions_and_ranges(string header, string status, string? body)
    {
        await using TestServer server = Start();
        string response = await Get(server, "/big.bin", header + "\r\n");
        Assert.StartsWith($"HTTP/1.1 {status} ", response, StringComparison.Ordinal);
        if (body is not null)
        {
            Assert.Equal(body, Body(response));
        }
        else if (status == "206")
        {
            Assert.Equal(120_000, Body(response).Length);
        }
    }

    [Fact]
    public async Task Compresses_and_picks_prepared_files()
    {
        await using TestServer server = Start(Site + "gzip on; brotli on; gzip_types text/plain; location ~ \\.js$ { gzip_static on; brotli_static on; }");
        string plain = Body(await Get(server, "/page.html"));
        string response = await Get(server, "/page.html", "Accept-Encoding: gzip\r\n");
        Assert.Contains("\r\nContent-Encoding: gzip\r\n", response, StringComparison.Ordinal);
        Assert.Contains("\r\nVary: Accept-Encoding\r\n", response, StringComparison.Ordinal);
        Assert.Contains("\r\nETag: W/\"", response, StringComparison.Ordinal);
        Assert.DoesNotContain("Accept-Ranges", response, StringComparison.Ordinal);
        Assert.Equal(plain, Unpack(response, s => new GZipStream(s, CompressionMode.Decompress)));
        response = await Get(server, "/page.html", "Accept-Encoding: gzip, br\r\n");
        Assert.Contains("\r\nContent-Encoding: br\r\n", response, StringComparison.Ordinal);
        Assert.Equal(plain, Unpack(response, s => new BrotliStream(s, CompressionMode.Decompress)));
        response = await Get(server, "/page.html", "Accept-Encoding: gzip\r\n", "HEAD");
        Assert.Contains("\r\nContent-Encoding: gzip\r\n", response, StringComparison.Ordinal);
        Assert.DoesNotContain("Content-Length", response, StringComparison.Ordinal);
        Assert.DoesNotContain("Content-Encoding", await Get(server, "/page.html", "Accept-Encoding: gzip\r\nRange: bytes=0-9\r\n"), StringComparison.Ordinal);
        Assert.DoesNotContain("Content-Encoding", await Get(server, "/hello", "Accept-Encoding: gzip\r\n"), StringComparison.Ordinal);

        response = await Get(server, "/app.js", "Accept-Encoding: gzip\r\n");
        Assert.Equal("gzip script", new StreamReader(new GZipStream(new MemoryStream(Encoding.Latin1.GetBytes(Body(response))), CompressionMode.Decompress)).ReadToEnd());
        response = await Get(server, "/app.js", "Accept-Encoding: gzip, br\r\n");
        Assert.Equal("brotli script", new StreamReader(new BrotliStream(new MemoryStream(Encoding.Latin1.GetBytes(Body(response))), CompressionMode.Decompress)).ReadToEnd());
        response = await Get(server, "/app.js");
        Assert.Equal("plain script", Body(response));
        Assert.Contains("\r\nVary: Accept-Encoding\r\n", response, StringComparison.Ordinal);
        Assert.Equal(0, server.Budget.UsedBy(Core.MemoryUse.Compression));
    }

    private static string Unpack(string response, Func<Stream, Stream> open)
    {
        byte[] data = Encoding.Latin1.GetBytes(Body(response));
        var joined = new MemoryStream();
        int position = 0;
        while (true)
        {
            int end = Array.IndexOf(data, (byte)'\r', position);
            int size = Convert.ToInt32(Encoding.ASCII.GetString(data, position, end - position), 16);
            if (size == 0)
            {
                joined.Position = 0;
                return new StreamReader(open(joined)).ReadToEnd();
            }

            joined.Write(data, end + 2, size);
            position = end + 4 + size;
        }
    }

    [Fact]
    public async Task Lists_directories_without_hidden_files()
    {
        await using TestServer server = Start(Site + "autoindex on; location /json/ { alias DIR/site/; index none; autoindex_format json; }");
        string page = Body(await Get(server, "/list/"));
        Assert.Contains("<a href=\"./b.txt\">b.txt</a>", page, StringComparison.Ordinal);
        Assert.Contains("<a href=\"./sub/\">sub/</a>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<x>", page, StringComparison.Ordinal);
        string json = Body(await Get(server, "/json/"));
        Assert.Contains("\"name\":\"index.html\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain(".git", json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/dir/index.html", "dir index")]
    [InlineData("/app?a=1", "app /app.php a=1")]
    [InlineData("/dir", "dir index")]
    [InlineData("/api/x", "named /api/x")]
    [InlineData("/strict/x", "404")]
    [InlineData("/arg?f=../../outside/secret.txt", "404")]
    [InlineData("/arg?f=dir/index.html", "dir index")]
    public async Task Try_files_takes_the_first_that_exists(string target, string expected)
    {
        await using TestServer server = Start(Site + """
            location / { try_files $uri $uri/index.html /app.php?$args; }
            location /api/ { try_files $uri @api; }
            location /strict/ { try_files $uri =404; }
            location /arg { try_files /$arg_f =404; }
            location @api { return 200 "named $uri"; }
            location = /app.php { return 200 "app $uri $args"; }
            """);
        string response = await Get(server, target);
        Assert.Equal(expected, expected.Length == 3 ? response[9..12] : Body(response));
    }

    [Fact]
    public async Task A_root_that_is_a_link_can_change()
    {
        await using TestServer server = Start("root DIR/current;");
        string link = Path.Combine(server.Folder, "current");
        string site = Path.Combine(server.Folder, "site");
        string next = Path.Combine(server.Folder, "next");
        Directory.CreateDirectory(Path.Combine(next, "dir"));
        await File.WriteAllTextAsync(Path.Combine(next, "index.html"), "new home");

        // Below the new root, a link back into the old one. It leads outside now.
        Link(Path.Combine(next, "list"), Path.Combine(site, "list"));
        Link(link, site);
        Assert.Equal("home", Body(await Get(server, "/index.html")));
        Assert.Equal("bb", Body(await Get(server, "/list/b.txt")));
        Assert.StartsWith("HTTP/1.1 404", await Get(server, "/missing"), StringComparison.Ordinal);

        Directory.Delete(link);
        Link(link, next);
        Assert.Equal("new home", Body(await Get(server, "/index.html")));
        Assert.StartsWith("HTTP/1.1 404", await Get(server, "/dir/index.html"), StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 404", await Get(server, "/list/b.txt"), StringComparison.Ordinal);

        // The folder of the test cannot be deleted with links in it.
        Directory.Delete(link);
        Directory.Delete(Path.Combine(next, "list"));
    }

    private static void Link(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        // Unlike a symbolic link, a junction needs no special right.
        using var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { RedirectStandardOutput = true });
        made!.WaitForExit();
        Assert.Equal(0, made.ExitCode);
    }

    [Fact]
    public async Task Large_files_reach_slow_clients_whole()
    {
        await using TestServer server = Start();
        byte[] content = new byte[9_000_001];
        new Random(5).NextBytes(content);
        await File.WriteAllBytesAsync(Path.Combine(server.Folder, "site", "large.bin"), content);
        using var client = new System.Net.Sockets.TcpClient { ReceiveBufferSize = 8192 };
        await client.ConnectAsync(server.Listener!.Address);
        System.Net.Sockets.NetworkStream stream = client.GetStream();

        // On one connection, so a wrong count in one answer would spoil the next.
        foreach ((int from, int to) in new[] { (0, content.Length), (4097, content.Length - 3), (0, 4096), (100, 4197), (0, content.Length) })
        {
            string range = to - from == content.Length ? "" : $"Range: bytes={from}-{to - 1}\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET /large.bin HTTP/1.1\r\nHost: h\r\n{range}\r\n"));
            await Task.Delay(50);
            var head = new StringBuilder();
            byte[] one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                await stream.ReadExactlyAsync(one);
                head.Append((char)one[0]);
            }

            Assert.Contains($"\r\nContent-Length: {to - from}\r\n", head.ToString(), StringComparison.Ordinal);
            byte[] body = new byte[to - from];
            await stream.ReadExactlyAsync(body);
            Assert.True(content.AsSpan(from, to - from).SequenceEqual(body));
        }
    }

    [Fact]
    public async Task A_client_that_leaves_during_a_large_file_harms_nobody()
    {
        await using TestServer server = Start();
        await File.WriteAllBytesAsync(Path.Combine(server.Folder, "site", "large.bin"), new byte[20_000_000]);
        for (int i = 0; i < 20; i++)
        {
            using var client = new System.Net.Sockets.TcpClient { LingerState = new System.Net.Sockets.LingerOption(true, 0) };
            await client.ConnectAsync(server.Listener!.Address);
            await client.GetStream().WriteAsync("GET /large.bin HTTP/1.1\r\nHost: h\r\n\r\n"u8.ToArray());
            await client.GetStream().ReadExactlyAsync(new byte[1000 * (i + 1)]);
        }

        Assert.Equal("home", Body(await Get(server, "/index.html")));
        Assert.DoesNotContain("[error]", server.ErrorLog, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cached_files_are_checked_again_and_closed()
    {
        await using TestServer server = Start(Site + "open_file_cache max=2; open_file_cache_valid 1s; open_file_cache_errors on;");
        string path = Path.Combine(server.Folder, "site", "page.html");
        Assert.Equal("home", Body(await Get(server, "/index.html")));
        for (int i = 0; i < 5; i++)
        {
            await Task.WhenAll(Enumerable.Range(0, 20).Select(n => Get(server, n % 3 == 0 ? "/index.html" : n % 3 == 1 ? "/page.html" : "/none")));
        }

        // Deleting must work although the file is held open, and is noticed after a second.
        File.Delete(path);
        await TestServer.Eventually(() => Get(server, "/page.html").Result.StartsWith("HTTP/1.1 404", StringComparison.Ordinal), "the deleted file is still served");
    }

    [Fact]
    public async Task Only_reads()
    {
        await using TestServer server = Start();
        string response = await Get(server, "/index.html", "Content-Length: 0\r\n", "POST");
        Assert.StartsWith("HTTP/1.1 405 ", response, StringComparison.Ordinal);
        Assert.Contains("\r\nAllow: GET, HEAD\r\n", response, StringComparison.Ordinal);
    }
}
