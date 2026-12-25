using NETWebServer.Http.Server.Tests;

namespace NETWebServer.Proxy.Tests;

/// <summary>FastCGI, uwsgi, SCGI and memcached.</summary>
public sealed class AppTests : ProxyTest
{
    private const string Ok = "Content-Type: text/plain\r\n\r\nok";

    private static AppBackend Php(string output = Ok) => new(AppKind.FastCgi, c => c.Send(AppCall.Records(output)));

    /// <summary>A site with scripts in DIR/site.</summary>
    private static TestServer StartPhp(AppBackend backend, string settings = "", string server = "", string http = "")
    {
        TestServer started = Start($"root DIR/site; location ~ \\.php {{ fastcgi_pass {backend.Address}; {settings} }} {server}", http);
        Directory.CreateDirectory(Path.Combine(started.Folder, "site", "sub"));
        File.WriteAllText(Path.Combine(started.Folder, "site", "index.php"), "");
        File.WriteAllText(Path.Combine(started.Folder, "site", "sub", "index.php"), "");
        File.WriteAllText(Path.Combine(started.Folder, "site", "cat.jpg"), "<?php evil();");
        File.WriteAllText(Path.Combine(started.Folder, "secret.php"), "");
        return started;
    }

    private static string Name(string kind) => kind.ToLowerInvariant();

    private static AppKind Kind(string kind) => Enum.Parse<AppKind>(kind);

    private static string Answer(string kind, string output) => kind == "FastCgi" ? AppCall.Records(output) : output;

    private static string App(string kind, AppBackend backend, string settings = "") =>
        $"location / {{ {Name(kind)}_pass {backend.Address}; {settings} {(kind == "FastCgi" ? "fastcgi_script_check off;" : "")} }}";

    // --- Parameters ---

    [Fact]
    public async Task Sends_the_usual_parameters_without_any_directive()
    {
        await using AppBackend backend = Php();
        await using TestServer server = StartPhp(backend);
        string response = await server.ExchangeAsync(Request("/index.php?a=b", "X-Test: 1\r\nContent-Type: text/x\r\nContent-Length: 4\r\n", "POST", "body"));
        Assert.Equal("200", Status(response));
        Assert.EndsWith("ok", Chunks(Body(response)), StringComparison.Ordinal);
        AppCall call = backend.Last;
        Assert.Null(backend.Error);
        Assert.Equal("body", call.Body);
        Assert.Equal("POST", call["REQUEST_METHOD"]);
        Assert.Equal("a=b", call["QUERY_STRING"]);
        Assert.Equal("text/x", call["CONTENT_TYPE"]);
        Assert.Equal("4", call["CONTENT_LENGTH"]);
        Assert.Equal("/index.php", call["SCRIPT_NAME"]);
        Assert.Equal("/index.php?a=b", call["REQUEST_URI"]);
        Assert.Equal("200", call["REDIRECT_STATUS"]);
        Assert.Equal("127.0.0.1", call["REMOTE_ADDR"]);
        Assert.Equal("HTTP/1.1", call["SERVER_PROTOCOL"]);
        Assert.Equal("shop.example", call["HTTP_HOST"]);
        Assert.Equal("1", call["HTTP_X_TEST"]);
        Assert.EndsWith("/site/index.php", call["SCRIPT_FILENAME"]!.Replace('\\', '/'), StringComparison.Ordinal);
        Assert.Null(call["PATH_INFO"]);
        Assert.Null(call["HTTPS"]);
        Assert.Null(call["HTTP_CONNECTION"]);
        Assert.Null(call["HTTP_CONTENT_LENGTH"]);
        Assert.Equal(call.Parameters.Count, call.Parameters.DistinctBy(p => p.Name).Count());
    }

    [Fact]
    public async Task Configured_parameters_win_over_defaults_and_headers()
    {
        await using AppBackend backend = Php();
        await using TestServer server = StartPhp(backend,
            "fastcgi_param SERVER_NAME one; fastcgi_param SERVER_NAME two; fastcgi_param HTTP_X_USER $remote_addr; fastcgi_param EMPTY \"\"; fastcgi_param GONE \"\" if_not_empty; fastcgi_param CONTENT_LENGTH 99; fastcgi_param PHP_VALUE \"memory_limit=64M\";");
        await server.ExchangeAsync(Request("/index.php", "X-User: admin\r\n"));
        AppCall call = backend.Last;
        Assert.Equal("two", call["SERVER_NAME"]);
        Assert.Equal("127.0.0.1", call["HTTP_X_USER"]);
        Assert.Equal("", call["EMPTY"]);
        Assert.Null(call["GONE"]);
        Assert.Equal("0", call["CONTENT_LENGTH"]);
        Assert.Equal("memory_limit=64M", call["PHP_VALUE"]);
    }

    [Fact]
    public async Task Dangerous_headers_do_not_arrive()
    {
        await using AppBackend backend = Php();
        await using TestServer server = StartPhp(backend);
        await server.ExchangeAsync(Request("/index.php",
            "Proxy: evil\r\nRedirect-Status: 1\r\nX_Under: 1\r\nX-Forwarded-Proto: https\r\nX-Real-IP: 9.9.9.9\r\nTE: trailers\r\nKeep-Alive: 1\r\nX-Good: 1\r\n"));
        Assert.Equal(["HTTP_HOST", "HTTP_X_GOOD"], backend.Last.Parameters.Select(p => p.Name).Where(n => n.StartsWith("HTTP_", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("/uploads/x.php")]
    [InlineData("/uploads/a/b/x.php")]
    [InlineData("/uploads//x.php")]
    [InlineData("/sub/../uploads/x.php")]
    [InlineData("/%75ploads/x.php")]
    [InlineData("/uploads/x.php/index.php")]
    public async Task Nothing_runs_in_a_denied_folder(string target)
    {
        await using AppBackend backend = Php();
        await using TestServer server = StartPhp(backend, "php_deny uploads sub/none;");
        Directory.CreateDirectory(Path.Combine(server.Folder, "site", "uploads", "a", "b"));
        File.WriteAllText(Path.Combine(server.Folder, "site", "uploads", "x.php"), "");
        File.WriteAllText(Path.Combine(server.Folder, "site", "uploads", "a", "b", "x.php"), "");
        Assert.Equal("404", Status(await server.ExchangeAsync(Request(target))));
        Assert.Empty(backend.Calls);

        // The rest of the site goes on, also where only the beginning of the name is the same.
        File.WriteAllText(Path.Combine(server.Folder, "site", "uploads.php"), "");
        Assert.Equal("200", Status(await server.ExchangeAsync(Request("/uploads.php"))));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("404", Status(await server.ExchangeAsync(Request("/UPLOADS/x.php"))));
        }
    }

    [Fact]
    public async Task Repeated_headers_are_joined()
    {
        await using AppBackend backend = Php();
        await using TestServer server = StartPhp(backend);
        await server.ExchangeAsync(Request("/index.php", "X-A: 1\r\nCookie: a=1\r\nx-a: 2\r\nCookie: b=2\r\n"));
        Assert.Equal("1, 2", backend.Last["HTTP_X_A"]);
        Assert.Equal("a=1; b=2", backend.Last["HTTP_COOKIE"]);
    }

    [Fact]
    public async Task Two_headers_that_look_the_same_to_the_application_are_refused()
    {
        await using AppBackend backend = Php();
        await using TestServer server = StartPhp(backend, http: "underscores_in_headers on;");
        Assert.Equal("400", Status(await server.ExchangeAsync(Request("/index.php", "X-User: good\r\nX_User: evil\r\n"))));
        Assert.Empty(backend.Calls);
        await server.ExchangeAsync(Request("/index.php", "X_User: good\r\n"));
        Assert.Equal("good", backend.Last["HTTP_X_USER"]);
    }

    // --- Which script runs ---

    [Theory]
    [InlineData("/cat.jpg/x.php")]
    [InlineData("/missing.php")]
    [InlineData("/index.php/more")]
    [InlineData("/index.phpx")]
    [InlineData("/index.php%20")]
    [InlineData("/index.php.")]
    [InlineData("/index.php::$DATA")]
    [InlineData("/%2e%2e/secret.php")]
    [InlineData("/index.php%00.jpg")]
    [InlineData("/INDEX~1.php")]
    public async Task Only_real_scripts_run(string path)
    {
        await using AppBackend backend = Php();
        await using TestServer server = StartPhp(backend);
        Assert.Contains(Status(await server.ExchangeAsync(Request(path))), (string[])["400", "404"]);
        Assert.Empty(backend.Calls);
    }

    [Fact]
    public async Task Links_cannot_lead_to_scripts_elsewhere()
    {
        await using AppBackend backend = Php();
        await using TestServer server = StartPhp(backend);
        string site = Path.Combine(server.Folder, "site");
        try
        {
            File.CreateSymbolicLink(Path.Combine(site, "out.php"), Path.Combine(server.Folder, "secret.php"));
            File.CreateSymbolicLink(Path.Combine(site, "pic.php"), Path.Combine(site, "cat.jpg"));
            File.CreateSymbolicLink(Path.Combine(site, "in.php"), Path.Combine(site, "index.php"));
        }
        catch (IOException)
        {
            Assert.Skip("This account may not create symbolic links.");
        }

        Assert.Equal("404", Status(await server.ExchangeAsync(Request("/out.php"))));
        Assert.Equal("404", Status(await server.ExchangeAsync(Request("/pic.php"))));
        Assert.Empty(backend.Calls);
        Assert.Equal("200", Status(await server.ExchangeAsync(Request("/in.php"))));
        await TestServer.Eventually(() => server.ErrorLog.Contains("must not be run", StringComparison.Ordinal), server.ErrorLog);
    }

    [Fact]
    public async Task The_path_is_split_and_the_index_added()
    {
        await using AppBackend backend = Php();
        await using TestServer server = StartPhp(backend, "fastcgi_split_path_info ^(.+?\\.php)(/.*)$;",
            server: $"location /sub/ {{ fastcgi_pass {backend.Address}; fastcgi_index index.php; }}");
        await server.ExchangeAsync(Request("/index.php/a/b"));
        Assert.Equal("/index.php", backend.Last["SCRIPT_NAME"]);
        Assert.Equal("/a/b", backend.Last["PATH_INFO"]);
        await server.ExchangeAsync(Request("/sub/"));
        Assert.Equal("/sub/index.php", backend.Last["SCRIPT_NAME"]);
        Assert.Null(backend.Last["PATH_INFO"]);
    }

    [Fact]
    public async Task A_front_controller_gets_every_path()
    {
        await using AppBackend backend = Php();
        await using TestServer server = Start($$"""
            root DIR/site; location / { try_files $uri /index.php$is_args$args; }
            location = /index.php { fastcgi_pass {{backend.Address}}; }
            """);
        Directory.CreateDirectory(Path.Combine(server.Folder, "site"));
        File.WriteAllText(Path.Combine(server.Folder, "site", "index.php"), "");
        Assert.Equal("200", Status(await server.ExchangeAsync(Request("/shop/item?x=1"))));
        Assert.Equal("/shop/item?x=1", backend.Last["REQUEST_URI"]);
        Assert.Equal("/index.php", backend.Last["SCRIPT_NAME"]);
        Assert.Equal("x=1", backend.Last["QUERY_STRING"]);
    }

    // --- Bodies ---

    [Theory]
    [InlineData("FastCgi", "")]
    [InlineData("FastCgi", "fastcgi_request_buffering off;")]
    [InlineData("Uwsgi", "")]
    [InlineData("Uwsgi", "uwsgi_request_buffering off;")]
    [InlineData("Scgi", "")]
    [InlineData("Scgi", "scgi_request_buffering off;")]
    public async Task Bodies_of_any_size_arrive(string kind, string settings)
    {
        await using var backend = new AppBackend(Kind(kind), c => c.Send(Answer(kind, Ok)));
        await using TestServer server = Start(App(kind, backend, settings));
        foreach (int size in (int[])[0, 1, 3000, 4096, 16_384, 16_385, 300_000])
        {
            string body = new([.. Enumerable.Range(0, size).Select(i => (char)('a' + (i % 23)))]);
            Assert.Equal("200", Status(await server.ExchangeAsync(Request("/up", $"Content-Length: {size}\r\n", "POST", body))));
            Assert.Equal(body, backend.Last.Body);
            Assert.Equal(size.ToString(System.Globalization.CultureInfo.InvariantCulture), backend.Last["CONTENT_LENGTH"]);

            // The length of a chunked body must be known before the application gets it.
            string chunked = size == 0 ? "0\r\n\r\n" : $"{size:x}\r\n{body}\r\n0\r\n\r\n";
            Assert.Equal("200", Status(await server.ExchangeAsync(Request("/up", "Transfer-Encoding: chunked\r\n", "POST", chunked))));
            Assert.Equal(body, backend.Last.Body);
            Assert.Equal(size.ToString(System.Globalization.CultureInfo.InvariantCulture), backend.Last["CONTENT_LENGTH"]);
        }

        Assert.Null(backend.Error);
    }

    [Fact]
    public async Task A_body_that_is_not_passed_on_has_no_length()
    {
        await using AppBackend backend = Php();
        await using TestServer server = StartPhp(backend, "fastcgi_pass_request_body off;");
        await server.ExchangeAsync(Request("/index.php", "Content-Length: 4\r\n", "POST", "body"));
        Assert.Equal("0", backend.Last["CONTENT_LENGTH"]);
        Assert.Equal("", backend.Last.Body);
    }

    // --- Responses ---

    [Theory]
    [InlineData("Status: 404 Not Found\r\nA: b\r\n\r\n", "404")]
    [InlineData("Status: 503\n\n", "503")]
    [InlineData("Location: /x\r\n\r\n", "302")]
    [InlineData("Status: 301 Moved\r\nLocation: /x\r\n\r\n", "301")]
    [InlineData("A: b\n\nbody", "200")]
    [InlineData("HTTP/1.1 201 Created\r\nA: b\r\n\r\n", "201")]
    [InlineData("Status: 100\r\n\r\n", "502")]
    [InlineData("Status: abc\r\n\r\n", "502")]
    [InlineData("Status: 200\r\nStatus: 404\r\n\r\n", "502")]
    [InlineData("\r\n\r\n", "502")]
    [InlineData("no colon\r\n\r\n", "502")]
    [InlineData("A: b\r\nTransfer-Encoding: chunked\r\n\r\n", "502")]
    [InlineData("Content-Length: 1\r\nContent-Length: 2\r\n\r\nab", "502")]
    [InlineData("A: b\0c\r\n\r\n", "502")]
    public async Task Reads_the_form_that_applications_send(string output, string status)
    {
        foreach (string kind in (string[])["FastCgi", "Uwsgi", "Scgi"])
        {
            await using var backend = new AppBackend(Kind(kind), c => c.Send(Answer(kind, output)));
            await using TestServer server = Start(App(kind, backend));
            string response = await server.ExchangeAsync(Get);
            Assert.Equal(status, Status(response));
            Assert.DoesNotContain("\r\nStatus:", response, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Records_may_arrive_byte_by_byte()
    {
        await using var backend = new AppBackend(AppKind.FastCgi, async c =>
        {
            foreach (char one in AppCall.Record(7, "PHP Warning: a\nb") + AppCall.Records("Content-Length: 5\r\n\r\nhello"))
            {
                await c.Send(one.ToString());
            }
        });
        await using TestServer server = StartPhp(backend);
        string response = await server.ExchangeAsync(Request("/index.php"));
        Assert.EndsWith("Content-Length: 5\r\nConnection: close\r\n\r\nhello", response, StringComparison.Ordinal);
        await TestServer.Eventually(() => server.ErrorLog.Contains("reports: ", StringComparison.Ordinal), "error output is not logged");
        Assert.DoesNotContain("a\nb", server.ErrorLog, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Error_output_is_limited()
    {
        await using var backend = new AppBackend(AppKind.FastCgi, async c =>
        {
            for (int i = 0; i < 100; i++)
            {
                await c.Send(AppCall.Record(7, new string('x', 1000)));
            }

            await c.Send(AppCall.Records(Ok));
        });
        await using TestServer server = StartPhp(backend);
        Assert.Equal("200", Status(await server.ExchangeAsync(Request("/index.php"))));
        await TestServer.Eventually(() => server.ErrorLog.Contains('x', StringComparison.Ordinal), "error output is not logged");
        Assert.InRange(server.ErrorLog.Count(c => c == 'x'), 1, 9000);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Content-Length: 100\r\n")]
    public async Task A_crash_in_the_middle_is_not_a_normal_end(string header)
    {
        await using var backend = new AppBackend(AppKind.FastCgi, c => c.Send(AppCall.Record(6, $"A: b\r\n{header}\r\nhalf")));
        await using TestServer server = StartPhp(backend);
        string response = await server.ExchangeAsync(Request("/index.php"));
        Assert.DoesNotContain("0\r\n\r\n", response, StringComparison.Ordinal);
        await TestServer.Eventually(() => server.ErrorLog.Contains("receiving the response failed", StringComparison.Ordinal), "the crash is not logged");
    }

    [Theory]
    [InlineData("garbage that is not FastCGI", "not FastCGI")]
    [InlineData("", "receiving the response failed")]
    public async Task Bad_answers_become_502(string answer, string reason)
    {
        await using var backend = new AppBackend(AppKind.FastCgi, c => c.Send(answer));
        await using TestServer server = StartPhp(backend);
        Assert.Equal("502", Status(await server.ExchangeAsync(Request("/index.php"))));
        await TestServer.Eventually(() => server.ErrorLog.Contains(reason, StringComparison.Ordinal), server.ErrorLog);
    }

    [Fact]
    public async Task Large_responses_and_head_requests_work()
    {
        string body = new('z', 200_000);
        await using var backend = new AppBackend(AppKind.FastCgi, async c =>
        {
            await c.Send(AppCall.Record(6, "A: b\r\n\r\n"));
            for (int i = 0; i < body.Length; i += 40_000)
            {
                await c.Send(AppCall.Record(6, body.Substring(i, 40_000), 7));
            }

            await c.Send(AppCall.Record(3, new string('\0', 8)));
        });
        await using TestServer server = StartPhp(backend);
        Assert.Equal(body, Chunks(Body(await server.ExchangeAsync(Request("/index.php")))));
        Assert.Equal("", Body(await server.ExchangeAsync(Request("/index.php", method: "HEAD"))));
    }

    [Fact]
    public async Task X_accel_redirect_and_intercepted_errors_work()
    {
        await using var backend = new AppBackend(AppKind.FastCgi, c => c.Send(AppCall.Records(
            c["QUERY_STRING"] == "file" ? "X-Accel-Redirect: /private/a\r\n\r\n" : "Status: 500\r\n\r\ndetails")));
        await using TestServer server = StartPhp(backend, "fastcgi_intercept_errors on; error_page 500 /broken;",
            "location /private/ { internal; return 200 inside; } location = /broken { return 200 sorry; }");
        Assert.EndsWith("inside", await server.ExchangeAsync(Request("/index.php?file")), StringComparison.Ordinal);
        Assert.EndsWith("sorry", await server.ExchangeAsync(Request("/index.php")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Another_server_is_tried_and_connections_are_never_mixed()
    {
        await using AppBackend backend = Php();
        await using TestServer server = Start(
            "location / { fastcgi_pass apps; fastcgi_script_check off; }", $"upstream apps {{ server 127.0.0.1:{Backend.DeadPort()}; server {backend.Address}; }}");
        for (int i = 1; i <= 3; i++)
        {
            Assert.Equal("200", Status(await server.ExchangeAsync(Get)));
            Assert.Equal(i, backend.Connections);
        }
    }

    // --- uwsgi and SCGI ---

    [Fact]
    public async Task Uwsgi_and_scgi_get_what_wsgi_needs()
    {
        foreach (string kind in (string[])["Uwsgi", "Scgi"])
        {
            await using var backend = new AppBackend(Kind(kind), c => c.Send("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"));
            await using TestServer server = Start(App(kind, backend));
            Assert.EndsWith("ok", await server.ExchangeAsync(Request("/a%20b?c")), StringComparison.Ordinal);
            Assert.Null(backend.Error);
            Assert.Equal("/a b", backend.Last["PATH_INFO"]);
            Assert.Equal("", backend.Last["SCRIPT_NAME"]);
            Assert.Equal("c", backend.Last["QUERY_STRING"]);
            Assert.Null(backend.Last["SCRIPT_FILENAME"]);
        }
    }

    [Fact]
    public async Task Uwsgi_sends_modifiers_and_explains_a_small_buffer()
    {
        await using var backend = new AppBackend(AppKind.Uwsgi, _ => Task.CompletedTask);
        await using TestServer server = Start(App("Uwsgi", backend, "uwsgi_modifier1 5; uwsgi_modifier2 3;"));
        Assert.Equal("502", Status(await server.ExchangeAsync(Request("/", $"X-Big: {new string('x', 5000)}\r\n"))));
        Assert.Equal("5 3", backend.Last["modifiers"]);
        await TestServer.Eventually(() => server.ErrorLog.Contains("buffer-size", StringComparison.Ordinal), server.ErrorLog);
    }

    // --- memcached ---

    private static AppBackend Memcached(params (string Key, int Flags, string Value)[] items) => new(AppKind.Memcached, async c =>
    {
        (string? key, int flags, string? value) = items.FirstOrDefault(i => c.Command == $"get {i.Key}");
        await c.Send(key is null ? "END\r\n" : $"VALUE {key} {flags} {value!.Length}\r\n{value}\r\nEND\r\n");
    });

    private static string Lookup(AppBackend backend, string settings = "") =>
        $"location / {{ set $memcached_key $uri; memcached_pass {backend.Address}; {settings} }} location @app {{ return 200 fallback; }}";

    [Fact]
    public async Task Values_come_from_memcached_on_one_connection()
    {
        string large = new('m', 100_000);
        await using AppBackend backend = Memcached(("/a.css", 0, "small"), ("/large", 0, large), ("/empty", 0, ""), ("/zip", 2, "zipped"));
        await using TestServer server = Start(Lookup(backend, "memcached_gzip_flag 2; error_page 404 = @app;"));
        string css = await server.ExchangeAsync(Request("/a.css"));
        Assert.Contains("Content-Type: text/css", css, StringComparison.Ordinal);
        Assert.DoesNotContain("X-Accel", css, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("small", Body(css));
        Assert.Equal(large, Body(await server.ExchangeAsync(Request("/large"))));
        Assert.Contains("Content-Length: 0", await server.ExchangeAsync(Request("/empty")), StringComparison.Ordinal);
        Assert.Contains("Content-Encoding: gzip", await server.ExchangeAsync(Request("/zip")), StringComparison.Ordinal);
        Assert.Equal("fallback", Body(await server.ExchangeAsync(Request("/none"))));
        Assert.Equal(1, backend.Connections);
    }

    [Fact]
    public async Task Only_reading_is_possible_and_keys_are_escaped()
    {
        await using AppBackend backend = Memcached();
        await using TestServer server = Start(Lookup(backend));
        Assert.Equal("405", Status(await server.ExchangeAsync(Request("/", "Content-Length: 1\r\n", "POST", "x"))));
        Assert.Empty(backend.Calls);
        Assert.Equal("404", Status(await server.ExchangeAsync(Request("/a%20delete%25"))));
        Assert.Equal("get /a%20delete%25", Assert.Single(backend.Calls).Command);
    }

    [Fact]
    public async Task A_body_never_reaches_memcached()
    {
        await using AppBackend backend = Memcached(("/", 0, "value"));
        await using TestServer server = Start(Lookup(backend));
        string response = await server.ExchangeAsync(Request("/", "Content-Length: 13\r\n", "GET", "flush_all\r\n\r\n"));
        Assert.Equal("value", Body(response));
        Assert.Equal("value", Body(await server.ExchangeAsync(Request("/", "Transfer-Encoding: chunked\r\n", "GET", "b\r\nflush_all\r\n\r\n0\r\n\r\n"))));
        Assert.All(backend.Calls, c => Assert.Equal("get /", c.Command));
    }

    [Theory]
    [InlineData("VALUE /other 0 2\r\nhi\r\nEND\r\n")]
    [InlineData("VALUE / 0 2\r\nhi!\r\nEND\r\n")]
    [InlineData("ERROR\r\n")]
    [InlineData("END\r\nVALUE / 0 2\r\nhi\r\nEND\r\n")]
    public async Task Wrong_answers_from_memcached_are_refused(string answer)
    {
        await using var backend = new AppBackend(AppKind.Memcached, c => c.Send(answer));
        await using TestServer server = Start(Lookup(backend));
        Assert.Equal("502", Status(await server.ExchangeAsync(Get)));
    }

    [Fact]
    public async Task A_head_request_does_not_leave_a_value_behind()
    {
        await using AppBackend backend = Memcached(("/", 0, new string('v', 50_000)), ("/b", 0, "right"));
        await using TestServer server = Start(Lookup(backend));
        Assert.Equal("", Body(await server.ExchangeAsync(Request("/", method: "HEAD"))));
        Assert.Equal("right", Body(await server.ExchangeAsync(Request("/b"))));
    }

    // --- Cache ---

    [Theory]
    [InlineData("FastCgi")]
    [InlineData("Uwsgi")]
    [InlineData("Scgi")]
    public async Task Answers_can_be_cached(string kind)
    {
        int count = 0;
        await using var backend = new AppBackend(Kind(kind), c => c.Send(Answer(kind, $"Cache-Control: max-age=60\r\nETag: \"a\"\r\n\r\nanswer {Interlocked.Increment(ref count)}")));
        await using TestServer server = Start(App(kind, backend, $"{Name(kind)}_cache apps;"), $"{Name(kind)}_cache_path cache keys_zone=apps:1m max_size=10m;");
        foreach (string client in (string[])["", "If-None-Match: \"b\"\r\n", "Range: bytes=0-5\r\n"])
        {
            string response = await server.ExchangeAsync(Request("/a", client));
            Assert.Contains("answer", response, StringComparison.Ordinal);
        }

        Assert.Equal("304", Status(await server.ExchangeAsync(Request("/a", "If-None-Match: \"a\"\r\n"))));
        Assert.Equal(1, count);
        Assert.Null(backend.Last["HTTP_RANGE"]);
        await server.ExchangeAsync(Request("/b"));
        Assert.Equal(2, count);
    }
}
