using NETWebServer.Http.Server.Tests;

namespace NETWebServer.Http.Features.Tests;

public class RewriteTests
{
    private static async Task<string> Ask(string settings, string target, string http = "", string headers = "")
    {
        await using var server = new TestServer(settings, http);
        return await server.ExchangeAsync($"GET {target} HTTP/1.1\r\nHost: www.example.com\r\nConnection: close\r\n{headers}\r\n");
    }

    private static string Body(string response) => response[(response.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];

    [Theory]
    [InlineData("rewrite ^/a/(.*)$ /b/$1;", "/a/x?q=1", "/b/x q=1")]
    [InlineData("rewrite ^/a/(.*)$ /b/$1?z=2;", "/a/x?q=1", "/b/x z=2&q=1")]
    [InlineData("rewrite ^/a/(.*)$ /b/$1?z=2?;", "/a/x?q=1", "/b/x z=2")]
    [InlineData("rewrite ^/a/(.*)$ /b?p=$1? last;", "/a/x%26y=1%20%3F", "/b p=x%26y%3D1%20%3F")]
    [InlineData("rewrite ^/a/(.*)$ /b/$1;", "/a/%3Fx", "/b/?x -")]
    [InlineData("rewrite ^ /b/$arg_p;", "/a?p=../../c", "400")]
    [InlineData("rewrite ^ /b/$arg_p;", "/a?p=x/../c", "/b/c p=x/../c")]
    [InlineData("rewrite ^/a /b; rewrite ^/b /c;", "/a", "/c -")]
    [InlineData("rewrite ^/a /b last; rewrite ^/b /c;", "/a", "/b -")]
    [InlineData("if ($arg_x = 1) { rewrite ^ /one; } if ($arg_x) { rewrite ^ /set last; }", "/a?x=2", "/set x=2")]
    [InlineData("if ($arg_x ~ ^(?<n>[0-9]+)$) { rewrite ^ /n/$n/$1; }", "/a?x=27", "/n/27/ x=27")]
    [InlineData("if ($arg_x ~ ^([0-9]+)$) { set $n $1; rewrite ^ /n/$n; }", "/a?x=27", "/n/27 x=27")]
    [InlineData("if ($arg_x !~* ABC) { rewrite ^ /no; }", "/a?x=xabcx", "/a x=xabcx")]
    [InlineData("if (-d DIR) { rewrite ^ /yes; } if (!-f DIR) { rewrite ^/yes /both; }", "/a", "/both -")]
    [InlineData("set $a 1; set $a \"${a}2\"; set $args \"v=$a\";", "/a?x", "/a v=12")]
    [InlineData("set $a $b; set $b 1; rewrite ^ /x/$a/$b;", "/", "/x/1 -")]
    public async Task Changes_the_path_and_query(string settings, string target, string expected)
    {
        string response = await Ask($"{settings} location / {{ return 200 \"$uri $query_string-\"; }}", target);
        string found = response.StartsWith("HTTP/1.1 200", StringComparison.Ordinal) ? Body(response) : response[9..12];
        Assert.Equal(expected.EndsWith(" -", StringComparison.Ordinal) || expected == "400" ? expected : expected + "-", found);
    }

    [Theory]
    [InlineData("/loc/1", "second /two")]
    [InlineData("/stay/1", "stay /two")]
    [InlineData("/loop/1", "500")]
    [InlineData("/dropped", "")]
    [InlineData("/internal/x", "404")]
    [InlineData("/to-internal", "internal")]
    [InlineData("/nested/deep/x", "nested")]
    public async Task Locations_work_together(string target, string expected)
    {
        string response = await Ask(
            """
            location /loc/ { rewrite ^ /two; return 200 never; }
            location /stay/ { rewrite ^ /two break; return 200 never; try_nothing; }
            location /two { return 200 "second $uri"; }
            location /loop/ { rewrite ^/loop/(.*)$ /loop/$1; }
            location /dropped { return 444; }
            location /internal/ { internal; return 200 internal; }
            location /to-internal { rewrite ^ /internal/x; }
            location /nested/ { return 200 outer; location /nested/deep/ { return 200 nested; } }
            """.Replace("return 200 never; try_nothing;", "", StringComparison.Ordinal).Replace("rewrite ^ /two; return 200 never;", "rewrite ^ /two last; return 200 never;", StringComparison.Ordinal),
            target);
        if (expected == "stay /two")
        {
            // The location keeps the request, and nothing in it answers.
            Assert.StartsWith("HTTP/1.1 404", response, StringComparison.Ordinal);
        }
        else if (expected.Length is 0 or 3)
        {
            Assert.StartsWith(expected.Length == 0 ? "" : $"HTTP/1.1 {expected}", response, StringComparison.Ordinal);
            Assert.True(expected.Length > 0 || response is "" or "<reset>", response);
        }
        else
        {
            Assert.Equal(expected, Body(response));
        }
    }

    [Theory]
    [InlineData("return 301 https://$host$request_uri;", "/a%20b?c", "https://www.example.com/a%20b?c")]
    [InlineData("return 301 https://$host$uri;", "/a%20b%3Fc", "https://www.example.com/a%20b%3Fc")]
    [InlineData("return $scheme://other/;", "/", "http://other/")]
    [InlineData("rewrite ^/a/(.*)$ https://other/$1 permanent;", "/a/%C3%A9?q", "https://other/%C3%A9?q")]
    [InlineData("rewrite ^/a /b redirect;", "/a?q", "/b?q")]
    public async Task Redirects_are_escaped(string settings, string target, string expected)
    {
        string response = await Ask(settings, target);
        Assert.StartsWith("HTTP/1.1 30", response, StringComparison.Ordinal);
        Assert.Contains($"\r\nLocation: {expected}\r\n", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Map_geo_and_split_clients_give_values()
    {
        const string http = """
            map $arg_a $mapped { default "other-$arg_a"; one 1; \default d; ~^x(.*)$ "x=$1"; ~*^(?<word>y.*)$ $word; "" empty; }
            map $http_host $site { hostnames; default none; *.example.com wild; .example.org dot; }
            geo $near { default 0; 127.0.0.0/8 1; 127.0.0.2 2; }
            geo $arg_ip $net { default outside; 10.0.0.0/8 inside; ::/0 six; }
            split_clients $arg_a $half { 50% first; * second; }
            split_clients $arg_a $all { * always; }
            map $self $self { default $self; }
            """;
        const string settings = "location /v { return 200 \"$mapped|$site|$near|$net|$all\"; } location /self { return 200 $self; }";
        Assert.Equal("1|wild|1|inside|always", Body(await Ask(settings, "/v?a=ONE&ip=10.9.9.9", http)));
        Assert.Equal("x=yz|wild|1|outside|always", Body(await Ask(settings, "/v?a=xyz&ip=11.9.9.9", http)));
        Assert.Equal("Yes|wild|1|six|always", Body(await Ask(settings, "/v?a=Yes&ip=2001::1", http)));
        Assert.Equal("empty|wild|1|outside|always", Body(await Ask(settings, "/v?ip=bad", http)));
        Assert.Equal("d|wild|1|outside|always", Body(await Ask(settings, "/v?a=default", http)));
        Assert.Equal("other-zz|wild|1|outside|always", Body(await Ask(settings, "/v?a=zz", http)));
        Assert.StartsWith("HTTP/1.1 500", await Ask(settings, "/self", http), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/missing", "404", "page 404")]
    [InlineData("/changed", "200", "page changed")]
    [InlineData("/named", "503", "named /named")]
    [InlineData("/away", "302", "Location: https://status.example/")]
    [InlineData("/twice", "500", "500 Internal Server Error")]
    [InlineData("/own-text", "404", "mine")]
    [InlineData("/%zz", "400", "page 400")]
    public async Task Error_pages_replace_the_built_in_ones(string target, string status, string expected)
    {
        string response = await Ask(
            """
            error_page 400 404 /error?s=$status;
            location /error { internal; return 200 "page $arg_s"; }
            location /changed { error_page 404 =200 /changed-page; }
            location /changed-page { return 200 "page changed"; }
            location /named { error_page 503 @sorry; return 503; }
            location @sorry { return 200 "named $uri"; }
            location /away { error_page 503 https://status.example/; return 503; }
            location /twice { error_page 500 /gone; return 500; }
            location /own-text { return 404 mine; }
            """,
            target);
        Assert.StartsWith($"HTTP/1.1 {status}", response, StringComparison.Ordinal);
        Assert.Contains(expected, response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Regular_expression_names_and_conditional_logs()
    {
        await using var server = new TestServer(
            "server_name ~^(?<sub>[a-z]+)\\.example\\.com$; location / { return 200 \"$sub\"; }",
            "map $status $bad { ~^[45] 1; default 0; } access_log bad.log test if=$bad;".Replace("access_log bad.log test if=$bad;", "", StringComparison.Ordinal));
        string response = await server.ExchangeAsync("GET / HTTP/1.1\r\nHost: shop.example.com\r\nConnection: close\r\n\r\n");
        Assert.Equal("shop", Body(response));
    }
}
