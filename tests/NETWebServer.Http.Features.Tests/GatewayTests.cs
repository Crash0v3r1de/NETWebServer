using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Http.Access;
using NETWebServer.Http.Gateway;
using NETWebServer.Http.Server.Tests;

namespace NETWebServer.Http.Features.Tests;

public sealed class GatewayTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("nws-gate-").FullName;
    private readonly ShowFeature _show = new();
    private readonly RSA _rsa = RSA.Create(2048);

    private string Files => _folder.Replace('\\', '/');

    public void Dispose()
    {
        _rsa.Dispose();
        Directory.Delete(_folder, true);
    }

    private TestServer Start(string settings, string http = "") => new(settings, http, extra: [new AccessFeature(), new GatewayFeature(), _show]);

    private static Task<string> Get(TestServer server, string target = "/", string headers = "", string method = "GET", string body = "") =>
        server.ExchangeAsync($"{method} {target} HTTP/1.1\r\nHost: h\r\nConnection: close\r\n{headers}{(body.Length > 0 ? $"Content-Length: {body.Length}\r\n" : "")}\r\n{body}");

    private static string StatusOf(string response) => response[9..12];

    private static string BodyOf(string response) => response[(response.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];

    private static string Basic(string pair) => $"Authorization: Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes(pair))}\r\n";

    private void Write(string name, string text) => File.WriteAllText(Path.Combine(_folder, name), text);

    // --- Passwords ---

    // Made with openssl; the lengths are those where the method changes.
    [Theory]
    [InlineData("$5$saltstring$5B8vYYiY.CVt1RlTTf8KbXBH3hsxY/GNooZaBBGWEc5", "Hello world!")]
    [InlineData("$6$saltstring$svn8UoSVapNtMuq1ukKS4tPQd8iKwSMHWjl/O817G3uBnIFNjnQJuesI68u4OTLiBFdcbYEdFCoEOfaS35inz1", "Hello world!")]
    [InlineData("$6$rounds=10000$saltstringsaltst$OW1/O6BYHV6BcXZu8QVeXbDWra3Oeqh0sbHbbMCVNSnCM/UrjmM0Dp8vOuZeHBy/YTBmSK6H9qs/y3RnOaw5v.", "Hello world!")]
    [InlineData("$5$zz$JO1pGapLH6AM5NBhnnNkocrGe3W6xeDXTVqo3bhfmZ8", "x")]
    [InlineData("$6$zz$ZzPMXOcjPk74VFLeOoWDOKxyQCgyo5CnoFMYakTZql8EZJP2t9U5uFj7I.WFce2flZxlHSPWdrGp38/ONGpsS/", "x")]
    [InlineData("$5$zz$xV9OsNrljcwFYkAyubwDRzckGzM8SSfOwnmyOiUQNz0", "abcdefghijabcdefghijabcdefghijab")]
    [InlineData("$6$zz$Qh3M8Uworpf/du5GXl8ZM4/gJakLQwtI7gLNq8tvPckC/Q6xKMaAZQ4quBUh6CS1HVKd0q2inF4Qb71Fn3k4B/", "abcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcd")]
    [InlineData("$5$a$lQxdm6CCnnLXHOudHRul71RH0SWGq65as82lmjR6K74", "abcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcdefghij")]
    [InlineData("$6$1234567890123456$rwvqUPfQW72KJqr9f4E0UgAIGg2yrPXWxldZK.Wp8IXbIfwg24Kx2CgvZkKU3zN.i0M7zxI2ctt5FAZA/fAcI/", "abcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcdefghij")]
    public void Knows_the_password_hashes_of_linux(string stored, string password)
    {
        PasswordHash hash = PasswordHash.Parse(stored, out _)!;
        Assert.True(hash.Verify(Encoding.UTF8.GetBytes(password)));
        Assert.False(hash.Verify(Encoding.UTF8.GetBytes(password + "!")));
        Assert.False(hash.Verify([]));
    }

    [Fact]
    public void Makes_password_hashes()
    {
        string stored = PasswordHash.Create("pä ss");
        PasswordHash hash = PasswordHash.Parse(stored, out _)!;
        Assert.True(hash.Verify("pä ss"u8));
        Assert.False(hash.Verify("pa ss"u8));
        Assert.NotEqual(stored, PasswordHash.Create("pä ss"));
        foreach (string weak in (string[])["{PLAIN}x", "$apr1$a$b", "{SHA}x", "$2y$05$x", "x", "", "$pbkdf2-sha256$1$AAAA$AAAA", "$6$x", "$6$$x", "$5$rounds=99999999$a$" + new string('a', 43)])
        {
            Assert.Null(PasswordHash.Parse(weak, out string? problem));
            Assert.NotNull(problem);
        }
    }

    [Fact]
    public async Task Basic_authentication()
    {
        Write("users", "# comment\nada:$6$saltstring$svn8UoSVapNtMuq1ukKS4tPQd8iKwSMHWjl/O817G3uBnIFNjnQJuesI68u4OTLiBFdcbYEdFCoEOfaS35inz1\n");
        await using TestServer server = Start($"auth_basic \"My area\"; auth_basic_user_file {Files}/users; show \"user=$remote_user\"; location /open {{ auth_basic off; show \"user=$remote_user\"; }}");
        string missing = await Get(server);
        Assert.Equal("401", StatusOf(missing));
        Assert.Contains("WWW-Authenticate: Basic realm=\"My area\", charset=\"UTF-8\"\r\n", missing, StringComparison.Ordinal);
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal("user=ada", BodyOf(await Get(server, "/", Basic("ada:Hello world!"))));
        }

        foreach (string wrong in (string[])[Basic("ada:hello world!"), Basic("eve:Hello world!"), Basic("ada"), Basic(":"), Basic("ada:"), "Authorization: Basic !\r\n", "Authorization: Basic\r\n", "Authorization: Bearer x\r\n", Basic("ada:" + new string('x', 600))])
        {
            Assert.Equal("401", StatusOf(await Get(server, "/", wrong)));
        }

        // Who somebody claims to be is not who they are.
        Assert.Equal("user=", BodyOf(await Get(server, "/open", Basic("ada:wrong"))));
        await TestServer.Eventually(() => server.ErrorLog.Contains("sent a wrong password for user \"eve\" or a wrong name", StringComparison.Ordinal), server.ErrorLog);
    }

    [Fact]
    public async Task Many_wrong_passwords_do_not_use_all_processors()
    {
        // Not the slowest hash: 120 of those need longer than the time limit of the test on a small machine.
        Write("users", "ada:$6$saltstring$svn8UoSVapNtMuq1ukKS4tPQd8iKwSMHWjl/O817G3uBnIFNjnQJuesI68u4OTLiBFdcbYEdFCoEOfaS35inz1\n");
        await using TestServer server = Start($"auth_basic a; auth_basic_user_file {Files}/users; show ok;");
        string[] all = await Task.WhenAll(Enumerable.Range(0, 120).Select(i => Get(server, "/", Basic($"ada:{i}"))));
        Assert.Contains(all, r => StatusOf(r) == "401");
        Assert.All(all, r => Assert.True(StatusOf(r) is "401" or "503", r));
        Assert.Equal("200", StatusOf(await Get(server, "/", Basic("ada:Hello world!"))));
    }

    // --- satisfy ---

    [Theory]
    [InlineData("deny all;", "", "200")]
    [InlineData("deny all;", "eve:x", "401")]
    [InlineData("deny all;", null, "401")]
    [InlineData("allow 127.0.0.1; deny all;", null, "200")]
    [InlineData("allow 10.0.0.1;", null, "401")]
    public async Task One_rule_can_be_enough(string rules, string? pair, string expected)
    {
        Write("users", "ada:$6$saltstring$svn8UoSVapNtMuq1ukKS4tPQd8iKwSMHWjl/O817G3uBnIFNjnQJuesI68u4OTLiBFdcbYEdFCoEOfaS35inz1\n");
        await using TestServer server = Start($"satisfy any; {rules} auth_basic a; auth_basic_user_file {Files}/users; show ok; location /all {{ satisfy all; {rules} show ok; }}");
        string response = await Get(server, "/", pair is null ? "" : Basic(pair.Length == 0 ? "ada:Hello world!" : pair));
        Assert.Equal(expected, StatusOf(response));
        Assert.Equal(expected == "401", response.Contains("WWW-Authenticate", StringComparison.Ordinal));
        Assert.Equal(rules == "deny all;" ? "403" : "401", StatusOf(await Get(server, "/all")));
    }

    // --- API keys ---

    [Fact]
    public async Task Api_keys()
    {
        (string key, string line) = ApiKey.Create("shop");
        Write("keys", line + "\n");
        await using TestServer server = Start(
            $"auth_api_key_file {Files}/keys; location / {{ auth_api_key api; show \"$api_key_name $remote_user\"; }} location /q {{ auth_api_key api key=$arg_key; show \"$api_key_name\"; }}");
        Assert.Equal("shop shop", BodyOf(await Get(server, "/", $"X-API-Key: {key}\r\n")));
        Assert.Equal("shop", BodyOf(await Get(server, $"/q?key={key}")));
        Assert.Equal("401", StatusOf(await Get(server, "/q", $"X-API-Key: {key}\r\n")));
        string refused = await Get(server, "/", $"X-API-Key: {key}0\r\n");
        Assert.Equal("401", StatusOf(refused));
        Assert.Contains("WWW-Authenticate: ApiKey realm=\"api\"\r\n", refused, StringComparison.Ordinal);
        Assert.Equal("401", StatusOf(await Get(server, "/", $"X-API-Key: {line[5..]}\r\n")));
        Assert.DoesNotContain(key, server.ErrorLog, StringComparison.Ordinal);
    }

    // --- Tokens ---

    private string KeySet(string id = "a", RSA? rsa = null)
    {
        RSAParameters key = (rsa ?? _rsa).ExportParameters(false);
        return $"{{\"keys\":[{{\"kty\":\"RSA\",\"kid\":\"{id}\",\"n\":\"{Base64Url.EncodeToString(key.Modulus)}\",\"e\":\"{Base64Url.EncodeToString(key.Exponent)}\"}}]}}";
    }

    private string Token(string claims, string id = "a", RSA? rsa = null)
    {
        long end = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60;
        string signed = $"{Base64Url.EncodeToString(Encoding.UTF8.GetBytes($"{{\"alg\":\"RS256\",\"kid\":\"{id}\"}}"))}.{Base64Url.EncodeToString(Encoding.UTF8.GetBytes($"{{{claims}{(claims.Length > 0 ? "," : "")}\"exp\":{end}}}"))}";
        return $"{signed}.{Base64Url.EncodeToString((rsa ?? _rsa).SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))}";
    }

    private static string Bearer(string token) => $"Authorization: Bearer {token}\r\n";

    [Fact]
    public async Task Tokens()
    {
        Write("jwks", KeySet());
        await using TestServer server = Start(
            $$"""
            auth_jwt api; auth_jwt_key_file {{Files}}/jwks; auth_jwt_issuer https://id.example; auth_jwt_audience shop;
            show "$remote_user $jwt_claim_sub $jwt_header_kid $plan";
            location /admin { auth_jwt_require $is_admin error=403; show ok; }
            location /cookie { auth_jwt api token=$cookie_t; show $jwt_payload; }
            location /open { auth_jwt off; show "-$jwt_claim_sub$plan-"; }
            """,
            "auth_jwt_claim_set $plan app plan; map $jwt_claim_role $is_admin { admin 1; default 0; }");
        const string Claims = "\"iss\":\"https://id.example\",\"aud\":\"shop\",\"sub\":\"ada\",\"app\":{\"plan\":\"gold\"}";
        string good = Token(Claims);
        Assert.Equal("ada ada a gold", BodyOf(await Get(server, "/", Bearer(good))));
        Assert.Equal("403", StatusOf(await Get(server, "/admin", Bearer(good))));
        Assert.Equal("200", StatusOf(await Get(server, "/admin", Bearer(Token(Claims + ",\"role\":\"admin\"")))));
        Assert.Contains("\"sub\":\"ada\"", await Get(server, "/cookie", $"Cookie: x=1; t={good}\r\n"), StringComparison.Ordinal);
        Assert.Equal("--", BodyOf(await Get(server, "/open", Bearer(good))));

        string missing = await Get(server);
        Assert.Equal("401", StatusOf(missing));
        Assert.Contains("WWW-Authenticate: Bearer realm=\"api\"\r\n", missing, StringComparison.Ordinal);
        using RSA other = RSA.Create(2048);
        foreach (string bad in (string[])[good + "A", "x", Token("\"iss\":\"https://id.example\",\"aud\":\"other\""), Token(Claims, "b"), Token(Claims, "a", other)])
        {
            string refused = await Get(server, "/", Bearer(bad));
            Assert.Equal("401", StatusOf(refused));
            Assert.Contains("error=\"invalid_token\"", refused, StringComparison.Ordinal);
        }

        await TestServer.Eventually(() => server.ErrorLog.Contains("its signature is wrong", StringComparison.Ordinal), server.ErrorLog);
        Assert.DoesNotContain(good[^40..], server.ErrorLog, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Keys_can_come_from_a_location()
    {
        using RSA second = RSA.Create(2048);
        _show.Texts["keys"] = KeySet();
        var time = Stopwatch.StartNew();
        await using TestServer server = Start("auth_jwt api; auth_jwt_key_request /jwks; show \"$jwt_claim_sub\"; location = /jwks { internal; show_text keys; }");
        string[] answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Get(server, "/", Bearer(Token("\"sub\":\"ada\"")))));
        Assert.All(answers, a => Assert.Equal("ada", BodyOf(a)));
        Assert.Equal(1, _show.CountOf("/jwks"));

        // Nothing about the client is told to the issuer.
        Assert.DoesNotContain("Bearer", _show.Seen.First(s => s.StartsWith("/jwks", StringComparison.Ordinal)), StringComparison.Ordinal);

        // An unknown key is looked for only once in a while, whatever clients send.
        _show.Texts["keys"] = KeySet("b", second);
        for (int i = 0; i < 5; i++)
        {
            string status = StatusOf(await Get(server, "/", Bearer(Token("\"sub\":\"ada\"", "b", second))));

            // After 10 seconds it may look again. A busy machine can take that long.
            Assert.True(status == "401" || time.Elapsed > TimeSpan.FromSeconds(9), status);
        }

        Assert.True(_show.CountOf("/jwks") == 1 || time.Elapsed > TimeSpan.FromSeconds(9));
        Assert.Equal("404", StatusOf(await Get(server, "/jwks", Bearer(Token("")))));
    }

    [Fact]
    public async Task Without_keys_nobody_gets_in()
    {
        await using TestServer server = Start("auth_jwt api; auth_jwt_key_request /none; show ok;  location /none { internal; show_text missing; }");
        Assert.Equal("500", StatusOf(await Get(server, "/", Bearer(Token("")))));
        Assert.Equal("500", StatusOf(await Get(server, "/", Bearer(Token("")))));
        Assert.Equal(1, _show.CountOf("/none"));
        await TestServer.Eventually(() => server.ErrorLog.Contains("cannot get the keys for tokens from \"/none\"", StringComparison.Ordinal), server.ErrorLog);
    }

    // --- auth_request ---

    [Fact]
    public async Task Another_location_can_decide()
    {
        await using TestServer server = Start(
            """
            location / { auth_request /check; auth_request_set $who $sent_http_x_user; show "$who $request_uri"; }
            location /denied { auth_request /check; error_page 401 = @login; show never; }
            location @login { show login; }
            location = /check { internal; show_status $http_x_want; add_header X-User "u-$http_x_name" always; add_header WWW-Authenticate Mine always; }
            """);
        Assert.Equal("u-ada /x?a=1", BodyOf(await Get(server, "/x?a=1", "X-Want: 204\r\nX-Name: ada\r\n", "POST", "body")));
        string refused = await Get(server, "/", "X-Want: 401\r\n");
        Assert.Equal("401", StatusOf(refused));
        Assert.Contains("WWW-Authenticate: Mine\r\n", refused, StringComparison.Ordinal);
        Assert.Equal("403", StatusOf(await Get(server, "/", "X-Want: 403\r\n")));
        Assert.Equal("500", StatusOf(await Get(server, "/", "X-Want: 302\r\n")));
        Assert.Equal("500", StatusOf(await Get(server, "/", "X-Want: 503\r\n")));
        Assert.Equal("login", BodyOf(await Get(server, "/denied", "X-Want: 401\r\n")));
        Assert.Equal("404", StatusOf(await Get(server, "/check", "X-Want: 204\r\n")));

        // The question is a GET without a body, and still knows what it is about.
        Assert.Contains("/check GET POST /x?a=1 ", string.Join('\n', _show.Seen), StringComparison.Ordinal);
        Assert.DoesNotContain("/check", server.AccessLog.Replace("GET /check HTTP/1.1|404", "", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    // --- Limits for verified users ---

    [Fact]
    public async Task Limits_by_user_wait_until_the_user_is_known()
    {
        (string one, string first) = ApiKey.Create("one");
        (string two, string second) = ApiKey.Create("two");
        Write("keys", $"{first}\n{second}\n");
        await using TestServer server = Start(
            $"auth_api_key a; auth_api_key_file {Files}/keys; limit_req zone=z burst=1 nodelay; limit_req_status 429; show ok;",
            "map $api_key_name $limited { default \"k-$api_key_name\"; } limit_req_zone $limited zone=z:32k rate=1r/m;");
        async Task<string> Ask(string key) => StatusOf(await Get(server, "/", $"X-API-Key: {key}\r\n"));
        Assert.Equal(["200", "200", "429", "429"], [await Ask(one), await Ask(one), await Ask(one), await Ask(one)]);
        Assert.Equal("401", await Ask("x"));
        Assert.Equal(["200", "200", "429"], [await Ask(two), await Ask(two), await Ask(two)]);
    }

    [Fact]
    public async Task Quotas()
    {
        (string one, string first) = ApiKey.Create("one");
        (string two, string second) = ApiKey.Create("two");
        Write("keys", $"{first}\n{second}\n");
        await using TestServer server = Start(
            $"auth_api_key a; auth_api_key_file {Files}/keys; quota zone=day limit=$plan; quota zone=month limit=3; show \"$quota_remaining\"; location /bad {{ quota zone=day limit=$arg_l; show ok; }}",
            "map $api_key_name $plan { two unlimited; default 2; } quota_zone $api_key_name zone=day:32k period=day; quota_zone $api_key_name zone=month:32k period=month;");
        Task<string> Ask(string key, string target = "/") => Get(server, target, $"X-API-Key: {key}\r\n");
        string answer = await Ask(one);
        Assert.Contains("RateLimit-Limit: 2\r\nRateLimit-Remaining: 1\r\nRateLimit-Reset: ", answer, StringComparison.Ordinal);
        Assert.Equal("401", StatusOf(await Ask("x")));
        Assert.Equal("0", BodyOf(await Ask(one)));
        string refused = await Ask(one);
        Assert.Equal("429", StatusOf(refused));
        Assert.Contains("\r\nRetry-After: ", refused, StringComparison.Ordinal);

        // The month does not count what the day refused.
        Assert.Equal(["2", "1", "0"], [BodyOf(await Ask(two)), BodyOf(await Ask(two)), BodyOf(await Ask(two))]);
        Assert.Equal("429", StatusOf(await Ask(two)));

        // A limit that is not a number must not mean "no limit".
        Assert.Equal("500", StatusOf(await Ask(two, "/bad?l=")));
        Assert.Equal("500", StatusOf(await Ask(two, "/bad?l=-1")));
    }

    [Fact]
    public async Task Quotas_are_exact_with_many_requests_at_once()
    {
        await using TestServer server = Start("quota zone=q limit=500; show ok;", "quota_zone $server_name-$arg_k zone=q:32k period=month;");
        int accepted = 0;
        await Parallel.ForAsync(0, 40, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (_, _) =>
        {
            string all = await server.ExchangeAsync(string.Concat(Enumerable.Repeat("GET /?k=a HTTP/1.1\r\nHost: h\r\n\r\n", 19)) + "GET /?k=a HTTP/1.1\r\nHost: h\r\nConnection: close\r\n\r\n");
            Interlocked.Add(ref accepted, all.Split("HTTP/1.1 200").Length - 1);
        });
        Assert.Equal(500, accepted);
    }

    [Theory]
    [InlineData("minute", "2026-12-25T10:20:59.9", 1)]
    [InlineData("hour", "2026-12-25T10:20:00", 2400)]
    [InlineData("day", "2026-12-25T23:59:00", 60)]
    [InlineData("month", "2026-12-31T23:59:59", 1)]
    [InlineData("month", "2028-02-28T00:00:00", 2 * 86400)]
    public void Periods_end_together(string name, string time, long left)
    {
        var period = Enum.Parse<QuotaPeriod>(name, ignoreCase: true);
        DateTime now = DateTime.Parse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        (long number, long seconds) = QuotaPeriods.At(period, now);
        Assert.Equal(left, seconds);
        Assert.Equal(number + 1, QuotaPeriods.At(period, now.AddSeconds(left)).Number);
    }

    // --- CORS ---

    [Fact]
    public async Task Cors()
    {
        (_, string line) = ApiKey.Create("x");
        Write("keys", line);
        await using TestServer server = Start(
            $$"""
            auth_api_key a; auth_api_key_file {{Files}}/keys;
            cors_allow_origin https://app.example https://*.shop.example; cors_allow_methods GET PUT; cors_allow_headers X-API-Key, Content-Type; cors_allow_credentials on; cors_max_age 1h; cors_expose_headers X-A;
            show ok; add_header Access-Control-Allow-Origin * always;
            location /public { auth_api_key off; cors_allow_origin *; cors_allow_credentials off; show ok; }
            """);
        string preflight = await Get(server, "/", "Origin: https://app.example\r\nAccess-Control-Request-Method: PUT\r\n", "OPTIONS");
        Assert.Equal("204", StatusOf(preflight));
        Assert.Contains("Access-Control-Allow-Origin: https://app.example\r\nAccess-Control-Allow-Credentials: true\r\nAccess-Control-Allow-Methods: GET, PUT\r\nAccess-Control-Allow-Headers: X-API-Key, Content-Type\r\nAccess-Control-Max-Age: 3600\r\n", preflight, StringComparison.Ordinal);

        // Also errors can be read, or a program would never learn what is wrong.
        string refused = await Get(server, "/", "Origin: https://a.b.shop.example\r\n");
        Assert.Equal("401", StatusOf(refused));
        Assert.Contains("Vary: Origin\r\nAccess-Control-Allow-Origin: https://a.b.shop.example\r\nAccess-Control-Allow-Credentials: true\r\nAccess-Control-Expose-Headers: X-A\r\n", refused, StringComparison.Ordinal);
        foreach (string origin in (string[])["https://evil.example", "http://app.example", "https://app.example.evil", "https://shop.example", "https://.shop.example.evil", "https://evil/.shop.example", "https://evil?.shop.example", "null", "https://app.example:8443"])
        {
            string other = await Get(server, "/", $"Origin: {origin}\r\nAccess-Control-Request-Method: PUT\r\n", "OPTIONS");
            Assert.DoesNotContain("Access-Control", other, StringComparison.Ordinal);
            Assert.Contains("Vary: Origin\r\n", other, StringComparison.Ordinal);
        }

        Assert.Equal("401", StatusOf(await Get(server, "/", "", "OPTIONS")));
        string open = await Get(server, "/public", "Origin: https://evil.example\r\n");
        Assert.Contains("Access-Control-Allow-Origin: *\r\n", open, StringComparison.Ordinal);
        Assert.DoesNotContain("Credentials", open, StringComparison.Ordinal);
    }

    // --- mirror ---

    [Fact]
    public async Task Copies_do_not_disturb_the_request()
    {
        await using TestServer server = Start(
            """
            mirror /copy; mirror /slow; mirror_max_body_size 1k; mirror_max_requests 6; show "$request_uri";
            location /copy { internal; show copy; } location /slow { internal; show_slow; } location /off { mirror off; show ok; }
            """);
        string answer = await Get(server, "/a?b=c", "X-A: 1\r\n", "POST", "body");
        Assert.Equal("/a?b=c", BodyOf(answer));
        await TestServer.Eventually(() => _show.CountOf("/copy") == 1 && _show.CountOf("/slow") == 1, string.Join('\n', _show.Seen));
        string copy = _show.Seen.First(s => s.StartsWith("/copy", StringComparison.Ordinal));
        Assert.Equal("/copy POST POST /a?b=c b=c h X-A=1 body", copy);

        Assert.Equal("200", StatusOf(await Get(server, "/off")));
        Assert.Equal("200", StatusOf(await Get(server, "/large", "", "POST", new string('x', 2000))));
        string chunked = await server.ExchangeAsync($"POST /chunks HTTP/1.1\r\nHost: h\r\nConnection: close\r\nTransfer-Encoding: chunked\r\n\r\n2\r\nab\r\n1\r\nc\r\n0\r\n\r\n");
        Assert.Equal("200", StatusOf(chunked));
        await TestServer.Eventually(() => _show.Seen.Any(s => s == "/copy POST POST /chunks  h  abc"), string.Join('\n', _show.Seen));
        Assert.Contains("a request of client 127.0.0.1", server.ErrorLog, StringComparison.Ordinal);

        // Slow copies cost nothing but their own place.
        for (int i = 0; i < 20; i++)
        {
            Assert.Equal("200", StatusOf(await Get(server)));
        }

        await TestServer.Eventually(() => server.ErrorLog.Contains("copies are being sent already", StringComparison.Ordinal), server.ErrorLog);
        _show.Release.SetResult();
        await TestServer.Eventually(() => server.Budget.UsedBy(Core.MemoryUse.Buffers) == 0 || server.Buffers.Rented == 0, "the bodies are given back");
    }

    // --- Configuration ---

    [Theory]
    [InlineData("auth_basic a;", "needs \"auth_basic_user_file\"")]
    [InlineData("auth_basic \"a$b\";", "no quotes, backslashes or variables")]
    [InlineData("auth_basic_user_file missing;", "cannot read")]
    [InlineData("auth_api_key a;", "needs \"auth_api_key_file\"")]
    [InlineData("auth_api_key a X-Key;", "must be \"key=\" and a variable")]
    [InlineData("auth_jwt a;", "needs \"auth_jwt_key_file\"")]
    [InlineData("auth_jwt a; auth_jwt_key_request keys;", "needs the path")]
    [InlineData("auth_jwt_algorithms none;", "unknown algorithm \"none\"")]
    [InlineData("auth_jwt_algorithms RS256 HS256;", "cannot be allowed in the same block")]
    [InlineData("auth_jwt_require yes;", "needs variables")]
    [InlineData("auth_request check;", "needs the path")]
    [InlineData("auth_request_set $uri x;", "cannot be changed")]
    [InlineData("satisfy some;", "\"all\" or \"any\"")]
    [InlineData("quota zone=x limit=1;", "there is no quota_zone")]
    [InlineData("quota zone=x limit=many;", "invalid limit")]
    [InlineData("cors_allow_origin https://a.example/;", "invalid origin")]
    [InlineData("cors_allow_origin a.example;", "invalid origin")]
    [InlineData("cors_allow_origin https://*.example;", "invalid origin")]
    [InlineData("cors_allow_origin https://*a.example.com;", "invalid origin")]
    [InlineData("cors_allow_origin null;", "invalid origin")]
    [InlineData("cors_allow_origin * https://a.example;", "already allows every site")]
    [InlineData("cors_allow_origin *; cors_allow_credentials on;", "would let every site act for the user")]
    [InlineData("mirror copy;", "needs the path")]
    [InlineData("mirror off; mirror /a;", "cannot be combined")]
    [InlineData("mirror_max_body_size 1g;", "kept in memory")]
    public void Reports_errors(string settings, string expected)
    {
        string path = Path.Combine(_folder, "bad.conf");
        File.WriteAllText(path, $"http {{ access_log off; server {{ {settings} }} }}");
        IHttpFeature[] features = [new AccessFeature(), new GatewayFeature()];
        ConfigResult result = new ConfigBinder([.. HttpCoreSettings.Directives, .. features.SelectMany(f => f.Directives)]).Bind(ConfigDocument.Load(path));
        var problems = new List<ConfigProblem>(result.Errors);
        if (problems.Count == 0)
        {
            Assert.Null(HttpConfig.Build(result, features, _ => null, problems));
        }

        Assert.Contains(problems, p => p.ToString().Contains(expected, StringComparison.Ordinal));
    }

    /// <summary>Answers in the content phase, reads the body as other handlers do, and remembers what it saw.</summary>
    private sealed class ShowFeature : IHttpFeature
    {
        public ConcurrentQueue<string> Seen { get; } = new();

        public ConcurrentDictionary<string, string> Texts { get; } = new();

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<DirectiveSpec> Directives { get; }

        public ShowFeature() => Directives =
        [
            new("show", GatewayFeature.All, 1, 1, c => Of(c).Text = ValueTemplate.Compile(c, 0)),
            new("show_status", GatewayFeature.All, 1, 1, c => Of(c).Status = ValueTemplate.Compile(c, 0)),
            new("show_text", GatewayFeature.All, 1, 1, c => Of(c).Name = c.Arg(0)),
            new("show_slow", GatewayFeature.All, 0, 0, c => Of(c).IsSlow = true),
        ];

        public int CountOf(string path) => Seen.Count(s => s.StartsWith(path + " ", StringComparison.Ordinal));

        public void Inherit(ConfigScope root) => root.Inherit<Settings>();

        public void AddHandlers(ConfigScope server, ConfigScope location, HandlerSet handlers) =>
            handlers.Add(Phase.Content, new Handler(this, location.Get<Settings>()));

        private static Settings Of(DirectiveContext c) => c.Scope.Get<Settings>();

        private sealed class Settings : IConfigSettings
        {
            public ValueTemplate? Text { get; set; }

            public ValueTemplate? Status { get; set; }

            public string? Name { get; set; }

            public bool IsSlow { get; set; }

            public void InheritFrom(IConfigSettings? outer)
            {
            }
        }

        private sealed class Handler(ShowFeature owner, Settings settings) : IPhaseHandler
        {
            public async ValueTask<PhaseResult> HandleAsync(HttpExchange exchange)
            {
                var body = new StringBuilder();
                byte[] buffer = new byte[100];
                int count;
                while (exchange.HasRequestBody && (count = await exchange.ReadBodyAsync(buffer)) > 0)
                {
                    body.Append(Encoding.ASCII.GetString(buffer.AsSpan(0, count)));
                }

                string a = exchange.TryGetHeader("x-a"u8, out ReadOnlySpan<byte> value) ? "X-A=" + Encoding.ASCII.GetString(value) : exchange.TryGetHeader("authorization"u8, out value) ? Encoding.ASCII.GetString(value) : "";
                owner.Seen.Enqueue($"{Encoding.ASCII.GetString(exchange.Path)} {Encoding.ASCII.GetString(exchange.MethodName)} {Encoding.ASCII.GetString(exchange.ClientMethodName)} {Encoding.ASCII.GetString(exchange.RawTarget)} {Encoding.ASCII.GetString(exchange.Query)} {Encoding.ASCII.GetString(exchange.Host)} {a} {body}");
                if (settings.IsSlow)
                {
                    await owner.Release.Task;
                }

                if (settings.Name is not null && !owner.Texts.ContainsKey(settings.Name))
                {
                    ErrorPages.Set(exchange, 502);
                    return PhaseResult.Done;
                }

                if (settings.Status is not null)
                {
                    ErrorPages.Set(exchange, int.Parse(settings.Status.Evaluate(exchange).Span, CultureInfo.InvariantCulture));
                    return PhaseResult.Done;
                }

                exchange.SetResponse(200, default, settings.Name is not null ? Encoding.UTF8.GetBytes(owner.Texts[settings.Name]) : settings.Text?.Evaluate(exchange) ?? default);
                return PhaseResult.Done;
            }
        }
    }
}
