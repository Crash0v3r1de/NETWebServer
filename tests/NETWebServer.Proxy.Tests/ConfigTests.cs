using NETWebServer.Configuration;
using NETWebServer.Http;
using NETWebServer.Http.Rewrite;
using NETWebServer.Http.Server.Tests;
using NETWebServer.Http.StaticFiles;

namespace NETWebServer.Proxy.Tests;

public sealed class ConfigTests : ProxyTest
{
    private static (IReadOnlyList<ConfigProblem> Errors, IReadOnlyList<ConfigProblem> Warnings) Load(string http, string main = "")
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, $"{main} http {{ {http} }}");
            IHttpFeature[] features = [new RewriteFeature(), new ProxyFeature(), new StaticFilesFeature()];
            ConfigResult result = new ConfigBinder([.. HttpCoreSettings.Directives, .. features.SelectMany(f => f.Directives)]).Bind(ConfigDocument.Load(path));
            var errors = new List<ConfigProblem>(result.Errors);
            HttpConfig.Build(result, features, _ => null, errors)?.Dispose();
            return (errors, result.Warnings);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("proxy_pass ftp://x;", "is not an address")]
    [InlineData("proxy_pass http://;", "is not an address")]
    [InlineData("proxy_pass http://a:99999;", "is not an address")]
    [InlineData("proxy_pass http://user@host/;", "is not an address")]
    [InlineData("proxy_pass http://a?x;", "must start with \"/\"")]
    [InlineData("proxy_pass http://empty;", "has no servers")]
    [InlineData("proxy_pass http://a; proxy_set_header Content-Length 5;", "writes \"Content-Length\" itself")]
    [InlineData("proxy_pass http://a; proxy_set_header Transfer-Encoding chunked;", "writes \"Transfer-Encoding\" itself")]
    [InlineData("proxy_pass http://a; proxy_set_header \"A B\" x;", "invalid header name")]
    [InlineData("proxy_pass http://a; proxy_set_header A \"x\\r\\nB: y\";", "not allowed in a header")]
    [InlineData("proxy_pass http://a; proxy_http_version 1.0;", "can only be \"1.1\"")]
    [InlineData("grpc_pass http://a:1;", "is not an address such as \"grpc://host:port\"")]
    [InlineData("grpc_pass grpc://a:1/path;", "is not an address")]
    [InlineData("grpc_pass grpc://a:1; proxy_pass http://a;", "cannot both be in one location")]
    [InlineData("grpc_pass grpc://a:1; grpc_cache x;", "directive \"grpc_cache\"")]
    [InlineData("proxy_pass http://a; proxy_next_upstream off error;", "cannot be used together")]
    [InlineData("proxy_pass http://a; proxy_next_upstream sometimes;", "unknown condition")]
    [InlineData("proxy_pass http://a; proxy_read_timeout 0;", "more than zero")]
    [InlineData("proxy_pass http://a; proxy_ssl_server_name off;", "always on")]
    [InlineData("proxy_pass https://a; proxy_ssl_trusted_certificate missing.pem;", "missing.pem")]
    [InlineData("proxy_pass http://a; proxy_set_header X $nothing;", "unknown variable")]
    [InlineData("proxy_pass http://a; resolver dns.example;", "is not the address of a DNS server")]
    public void Reports_errors(string location, string expected)
    {
        string upstream = location.Contains("empty", StringComparison.Ordinal) ? "upstream empty { }" : "";
        Assert.Contains(expected, Assert.Single(Load($"{upstream} server {{ location / {{ {location} }} }}").Errors).ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("location ~ x { proxy_pass http://a/b; }", "cannot have a path")]
    [InlineData("location @x { proxy_pass http://a/b; }", "cannot have a path")]
    [InlineData("proxy_pass http://a;", "not allowed in \"server\"")]
    public void Reports_errors_in_servers(string server, string expected) =>
        Assert.Contains(expected, Assert.Single(Load($"server {{ {server} }}").Errors).ToString(), StringComparison.Ordinal);

    [Theory]
    [InlineData("upstream a { server b wight=2; }", "invalid parameter")]
    [InlineData("upstream a { server b/x; }", "is not the address of a server")]
    [InlineData("upstream a { server b backup; }", "only backup servers")]
    [InlineData("upstream a { server b; } upstream A { server c; }", "exists already")]
    [InlineData("upstream a:80 { server b; }", "cannot be the name")]
    [InlineData("upstream a { server b; least_conn; ip_hash; }", "already chosen how to balance")]
    [InlineData("upstream a { server b; hash $uri ketama; }", "invalid parameter")]
    [InlineData("upstream a { server b; hash $nothing; }", "nothing")]
    [InlineData("upstream a { server b; server c backup; ip_hash; }", "does not support \"backup\"")]
    [InlineData("upstream a { server b slow_start=30s; random; }", "does not support \"slow_start\"")]
    [InlineData("upstream a { server b weight=20000; hash $uri consistent; }", "10000")]
    [InlineData("upstream a { server b; random three; }", "invalid parameter")]
    [InlineData("upstream a { server b; least_time total; }", "invalid parameter")]
    [InlineData("upstream a { server b; sticky route $x; }", "must be \"sticky cookie\"")]
    [InlineData("upstream a { server b; sticky cookie id path=/;x; }", "unknown")]
    [InlineData("upstream a { server b; sticky cookie id samesite=maybe; }", "invalid parameter")]
    [InlineData("upstream a { server b; health_check uri=healthz; }", "invalid parameter")]
    [InlineData("upstream a { server b; health_check interval=10ms; }", "invalid parameter")]
    [InlineData("upstream a { server b; health_check match=m; }", "no \"match m\" block")]
    [InlineData("match m { status 99; } upstream a { server b; }", "invalid status")]
    [InlineData("match m { body ~ \"(\"; } upstream a { server b; }", "invalid regular expression")]
    [InlineData("upstream a { server b; circuit_breaker errors=0%; }", "invalid parameter")]
    [InlineData("upstream a { server b; retry_budget 20; }", "must be a share")]
    [InlineData("upstream a { server b; queue 5 timeout=x; }", "invalid parameter")]
    public void Reports_errors_in_groups(string http, string expected) =>
        Assert.Contains(expected, Assert.Single(Load(http).Errors).ToString(), StringComparison.Ordinal);

    [Theory]
    [InlineData("proxy_cache_path DIR max_size=1g;", "", "needs \"keys_zone=name:size\"")]
    [InlineData("proxy_cache_path DIR keys_zone=a:1k max_size=1g;", "", "invalid parameter")]
    [InlineData("proxy_cache_path DIR keys_zone=a:1m max_size=1g levels=1:9;", "", "invalid parameter")]
    [InlineData("proxy_cache_path DIR keys_zone=a:1m max_size=1g inactive=0;", "", "invalid parameter")]
    [InlineData("proxy_cache_path DIR keys_zone=a:1m max_size=1g purger=on;", "", "unknown parameter")]
    [InlineData("proxy_cache_path DIR keys_zone=a:1m max_size=1g; proxy_cache_path DIR/ keys_zone=b:1m max_size=1g;", "", "belongs to another cache")]
    [InlineData("proxy_cache_path DIR keys_zone=a:1m max_size=1g; proxy_cache_path DIR2 keys_zone=a:1m max_size=1g;", "", "already")]
    [InlineData("", "proxy_cache a;", "there is no cache \"a\"")]
    [InlineData("", "proxy_cache $host;", "cannot contain variables")]
    [InlineData("", "proxy_cache_methods GET POST;", "only the answers to GET and HEAD")]
    [InlineData("", "proxy_cache_use_stale sometimes;", "unknown condition")]
    [InlineData("proxy_cache_path DIR keys_zone=a:1m max_size=1g;", "proxy_cache a; proxy_method POST;", "\"proxy_method\"")]
    public void Reports_errors_about_caches(string http, string location, string expected)
    {
        http = http.Replace("DIR", Path.Combine(Path.GetTempPath(), "nws-none").Replace('\\', '/'), StringComparison.Ordinal);
        Assert.Contains(expected, Assert.Single(Load($"{http} server {{ location / {{ proxy_pass http://a; {location} }} }}").Errors).ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "", "can fill the disk")]
    [InlineData("max_size=1g", "proxy_cache_key $uri;", "does not contain \"$host\"")]
    [InlineData("max_size=1g", "proxy_ignore_headers Vary;", "meant for another")]
    [InlineData("max_size=1g", "proxy_cache_key $scheme${host}$uri; proxy_ignore_headers Expires;", null)]
    public void Warns_about_caches(string path, string location, string? expected)
    {
        (IReadOnlyList<ConfigProblem> errors, IReadOnlyList<ConfigProblem> warnings) =
            Load($"proxy_cache_path nws-none keys_zone=a:1m {path}; server {{ location / {{ proxy_pass http://a; proxy_cache a; {location} }} }}");
        Assert.Empty(errors);
        if (expected is null)
        {
            Assert.Empty(warnings);
        }
        else
        {
            Assert.Contains(expected, Assert.Single(warnings).ToString(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("proxy_pass http://$http_host;", "lets clients choose")]
    [InlineData("proxy_pass http://${arg_to}.example;", "lets clients choose")]
    [InlineData("proxy_pass https://a; proxy_ssl_verify off;", "anyone between the servers")]
    [InlineData("proxy_pass http://a; proxy_pass_header Server;", "is not passed on")]
    public void Warns(string location, string expected)
    {
        (IReadOnlyList<ConfigProblem> errors, IReadOnlyList<ConfigProblem> warnings) = Load($"server {{ location / {{ {location} }} }}");
        Assert.Empty(errors);
        Assert.Contains(expected, Assert.Single(warnings).ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inherits_as_nginx_does()
    {
        await using var backend = new Backend();
        await using TestServer server = Start(
            $"proxy_set_header X-Server 1; location / {{ proxy_pass http://{backend.Address}; }} location /own {{ proxy_set_header X-Own 1; proxy_pass http://{backend.Address}; location /own/deep {{ return 200 deep; }} }}",
            "proxy_set_header X-Http 1; upstream late { server 127.0.0.1:1; }");
        await server.ExchangeAsync(Get);
        Assert.Equal("1", backend.Last.Header("X-Server"));
        Assert.Null(backend.Last.Header("X-Http"));
        await server.ExchangeAsync(Request("/own"));
        Assert.Equal("1", backend.Last.Header("X-Own"));
        Assert.Null(backend.Last.Header("X-Server"));
        Assert.Equal("deep", Body(await server.ExchangeAsync(Request("/own/deep"))));
    }

    [Theory]
    [InlineData("php_pool app { server 127.0.0.1:9000; }", "php:app", null)]
    [InlineData("php_pool app { server 127.0.0.1:9000; }", "php:other", "there is no php_pool \"other\"")]
    [InlineData("", "php:app", "there is no php_pool \"app\"")]
    [InlineData("php_pool app { server nowhere; }", "php:app", "is not an address")]
    [InlineData("php_pool app { server http://a:1; }", "php:app", "is not an address")]
    [InlineData("php_mode managed; php_pool app { }", "php:app", "needs a file of its own")]
    public void Checks_php_pools(string main, string address, string? expected)
    {
        IReadOnlyList<ConfigProblem> errors = Load($"server {{ location / {{ fastcgi_pass {address}; }} }}", main).Errors;
        if (expected is null)
        {
            Assert.Empty(errors);
        }
        else
        {
            Assert.Contains(errors, e => e.ToString().Contains(expected, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void A_managed_pool_needs_its_service_and_account()
    {
        string file = Path.Combine(Directory.CreateTempSubdirectory("nws-").FullName, "nwsnone.conf");
        try
        {
            File.WriteAllText(file, "php_pool nwsnone { }");
            ConfigProblem error = Assert.Single(Load("server { location / { fastcgi_pass php:nwsnone; } }", $"php_mode managed; include \"{file.Replace('\\', '/')}\";").Errors);

            // The message has the command that repairs it.
            Assert.Contains(OperatingSystem.IsWindows() ? @"tools\windows\New-PhpPool.ps1 -Name nwsnone" : "tools/linux/new-php-pool.sh --name nwsnone", error.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
        }
    }

    [Theory]
    [InlineData("fastcgi_pass a;", "needs a port")]
    [InlineData("fastcgi_pass http://a:1;", "is not an address")]
    [InlineData("fastcgi_pass a:1/x;", "is not an address")]
    [InlineData("scgi_pass a:1; uwsgi_pass a:1;", "cannot both be in one location")]
    [InlineData("fastcgi_pass a:1; fastcgi_param PHP_VALUE $args;", "cannot contain variables")]
    [InlineData("fastcgi_pass a:1; fastcgi_param PHP_ADMIN_VALUE \"x=$http_x\";", "cannot contain variables")]
    [InlineData("uwsgi_pass a:1; uwsgi_param UWSGI_FILE $uri;", "cannot contain variables")]
    [InlineData("uwsgi_pass a:1; uwsgi_modifier1 22;", "is not allowed")]
    [InlineData("fastcgi_pass a:1; fastcgi_keep_conn on;", "is not supported")]
    [InlineData("fastcgi_pass a:1; fastcgi_split_path_info ^(.+)$;", "needs two groups")]
    [InlineData("fastcgi_pass a:1; fastcgi_script_extensions php;", "is not an ending")]
    [InlineData("memcached_pass a:1;", "unknown variable")]
    public void Reports_errors_for_applications(string location, string expected) =>
        Assert.Contains(expected, Assert.Single(LoadApps(location).Errors).ToString(), StringComparison.Ordinal);

    [Theory]
    [InlineData("fastcgi_pass 10.0.0.1:9000;", "without encryption")]
    [InlineData("scgi_pass far;", "without encryption")]
    [InlineData("fastcgi_pass 127.0.0.1:9000; fastcgi_script_check off;", "uploaded picture")]
    [InlineData("fastcgi_pass $http_x:9000;", "lets clients choose")]
    public void Warns_about_applications(string location, string expected) =>
        Assert.Contains(expected, Assert.Single(LoadApps(location).Warnings).ToString(), StringComparison.Ordinal);

    [Theory]
    [InlineData("fastcgi_pass 127.0.0.1:9000;")]
    [InlineData("fastcgi_pass [::1]:9000;")]
    [InlineData("fastcgi_pass unix:/run/php/fpm.sock;")]
    [InlineData("uwsgi_pass uwsgi://localhost:3031;")]
    [InlineData("uwsgi_pass suwsgi://app.example:3031;")]
    [InlineData("scgi_pass near;")]
    public void Accepts_applications(string location)
    {
        (IReadOnlyList<ConfigProblem> errors, IReadOnlyList<ConfigProblem> warnings) = LoadApps(location);
        Assert.Empty(errors);
        Assert.Empty(warnings);
    }

    private static (IReadOnlyList<ConfigProblem> Errors, IReadOnlyList<ConfigProblem> Warnings) LoadApps(string location) =>
        Load($"upstream near {{ server 127.0.0.1:1; }} upstream far {{ server 127.0.0.1:1; server 10.0.0.1:1; }} server {{ location / {{ {location} }} }}");
}
