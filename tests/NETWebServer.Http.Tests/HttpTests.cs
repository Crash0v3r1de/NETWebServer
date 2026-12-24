using System.Net;
using System.Text;
using NETWebServer.Configuration;

namespace NETWebServer.Http.Tests;

public class PathNormalizerTests
{
    private static string? Normalize(string path)
    {
        byte[] input = Encoding.Latin1.GetBytes(path);
        byte[] output = new byte[input.Length];
        bool ok = PathNormalizer.TryNormalize(input, output, out int length);
        string? result = ok ? Encoding.Latin1.GetString(output, 0, length) : null;

        // The fast check may be pessimistic, but must never call a path normal that is not.
        if (PathNormalizer.IsNormal(input))
        {
            Assert.Equal(path, result);
        }

        return result;
    }

    [Theory]
    [InlineData("/", "/")]
    [InlineData("/a/b.html", "/a/b.html")]
    [InlineData("/a.b/..c/d..", "/a.b/..c/d..")]
    [InlineData("//a///b//", "/a/b/")]
    [InlineData("/./a/./b/.", "/a/b/")]
    [InlineData("/a/b/../c", "/a/c")]
    [InlineData("/a/..", "/")]
    [InlineData("/a/../", "/")]
    [InlineData("/%61%2Fb", "/a/b")]
    [InlineData("/a/%2e%2E/b", "/b")]
    [InlineData("/a%2F..%2Fb", "/b")]
    [InlineData("/%252e%252e/x", "/%2e%2e/x")]
    [InlineData("/a/...", "/a/...")]
    [InlineData("/%C3%A9", "/\u00c3\u00a9")]
    public void Normalises(string path, string expected) => Assert.Equal(expected, Normalize(path));

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("/..")]
    [InlineData("/../a")]
    [InlineData("/a/../../b")]
    [InlineData("/%2e%2e/b")]
    [InlineData("/a%2f..%2f..%2fb")]
    [InlineData("/%")]
    [InlineData("/%4")]
    [InlineData("/%zz")]
    [InlineData("/%00")]
    [InlineData("/a%0Ab")]
    [InlineData("/%7f")]
    public void Refuses(string path) => Assert.Null(Normalize(path));

    /// <summary>Compares with a simple string version, and checks that normalising twice changes nothing.</summary>
    [Fact]
    public void Random_paths_match_the_simple_version()
    {
        string[] parts = ["/", "/", ".", "..", "a", "b", "%2e", "%2F", "%25", "%61", "...", "a.", "%"];
        var random = new Random(4);
        for (int i = 0; i < 200_000; i++)
        {
            string path = "/" + string.Concat(Enumerable.Range(0, random.Next(9)).Select(_ => parts[random.Next(parts.Length)]));
            string? result = Normalize(path);
            Assert.Equal(Simple(path), result);
            if (result is not null)
            {
                string plain = result.Replace("%", "p", StringComparison.Ordinal);
                Assert.Equal(plain, Normalize(plain));
            }
        }
    }

    private static string? Simple(string path)
    {
        var decoded = new StringBuilder();
        for (int i = 0; i < path.Length; i++)
        {
            if (path[i] != '%')
            {
                decoded.Append(path[i]);
            }
            else if (i + 2 < path.Length && Uri.IsHexDigit(path[i + 1]) && Uri.IsHexDigit(path[i + 2]))
            {
                decoded.Append((char)Convert.ToInt32(path.Substring(i + 1, 2), 16));
                i += 2;
            }
            else
            {
                return null;
            }
        }

        string[] segments = decoded.ToString().Split('/');
        var result = new List<string>();
        foreach (string segment in segments.Where(s => s is not ("" or ".")))
        {
            if (segment != "..")
            {
                result.Add(segment);
            }
            else if (result.Count == 0)
            {
                return null;
            }
            else
            {
                result.RemoveAt(result.Count - 1);
            }
        }

        string joined = "/" + string.Join('/', result);
        return segments[^1] is "" or "." or ".." && joined != "/" ? joined + "/" : joined;
    }
}

public sealed class HttpConfigTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("nws-http-").FullName;

    public void Dispose() => Directory.Delete(_directory, true);

    private HttpConfig? Build(string text, out List<string> errors)
    {
        string path = Path.Combine(_directory, "test.conf");
        File.WriteAllText(path, text);
        IHttpFeature[] features = [new ReturnFeature()];
        ConfigResult result = new ConfigBinder([.. HttpCoreSettings.Directives, .. features.SelectMany(f => f.Directives)]).Bind(ConfigDocument.Load(path));
        var problems = new List<ConfigProblem>(result.Errors);
        HttpConfig? config = result.Ok ? HttpConfig.Build(result, features, _ => null, problems) : null;
        errors = [.. problems.Select(p => p.Message)];
        return config;
    }

    [Fact]
    public void Chooses_server_and_location()
    {
        HttpConfig config = Build(
            """
            http {
                client_max_body_size 5k;
                server { listen 80; server_name first; }
                server { listen 80 default_server; listen [::1]:81; server_name second Other.example;
                    location / { }
                    location /a/ { client_max_body_size 0; }
                    location = /a/b { client_max_body_size 7; }
                }
            }
            """,
            out List<string> errors)!;
        Assert.Empty(errors);
        Assert.Equal(2, config.Listeners.Count);
        HttpListenerSettings listener = config.Listeners[0];
        Assert.Equal("first", listener.FindServer("FIRST"u8).Name);
        Assert.Equal("second", listener.FindServer("other.EXAMPLE."u8).Name);
        Assert.Equal("second", listener.FindServer("unknown"u8).Name);
        Assert.Equal("second", listener.FindServer(default).Name);
        ServerSettings server = listener.DefaultServer;
        Assert.Equal(7, server.FindLocation("/a/b"u8).MaxBodyBytes);
        Assert.Equal(long.MaxValue, server.FindLocation("/a/bc"u8).MaxBodyBytes);
        Assert.Equal(5120, server.FindLocation("/a"u8).MaxBodyBytes);
    }

    [Fact]
    public void Default_limits_are_the_planned_ones()
    {
        HttpConfig config = Build("http { server { } }", out _)!;
        Assert.Equal(256, config.ConnectionsPerClient);
        HttpListenerSettings listener = Assert.Single(config.Listeners);
        Assert.Equal(new IPEndPoint(IPAddress.Any, 80), listener.Address);
        ServerSettings server = listener.DefaultServer;
        Assert.Equal((15_000, 75_000, 1000, 32768, 100), (server.HeaderTimeoutMs, server.KeepAliveTimeoutMs, server.KeepAliveRequests, server.MaxHeadBytes, server.MaxHeaders));
        Assert.Equal((1 << 20, 30_000, ServerTokens.Off), (server.Root.MaxBodyBytes, server.Root.BodyTimeoutMs, server.Root.ServerTokens));
    }

    [Theory]
    [InlineData("listen x;", "invalid address")]
    [InlineData("listen 70000;", "invalid address")]
    [InlineData("listen 10.1:80;", "invalid address")]
    [InlineData("listen 80 ssl;", "not supported yet")]
    [InlineData("listen 80; listen 80;", "already listens")]
    [InlineData("listen 80; listen 127.0.0.1:80;", "already covers it")]
    [InlineData("listen 80; } server { listen 80; server_name a; } server { listen 80; server_name A;", "used twice")]
    [InlineData("listen 80 default_server; } server { listen 80 default_server;", "already has a default server")]
    [InlineData("server_name *.a;", "not supported yet")]
    [InlineData("server_name a/b;", "invalid server name")]
    [InlineData("location a { }", "must start with a slash")]
    [InlineData("location /a/../b { }", "never match")]
    [InlineData("location /a { } location /a { }", "defined twice")]
    [InlineData("location ~ /a { }", "not supported yet")]
    [InlineData("return 200 \"$host\";", "not supported yet")]
    [InlineData("return 302 \"http://a\\r\\nX: y\";", "not allowed")]
    [InlineData("return http://$host/;", "not supported yet")]
    [InlineData("return \"http://a\\r\\nX: y\";", "not allowed")]
    [InlineData("return 99;", "between 200 and 599")]
    [InlineData("large_client_header_buffers 8 8k;", "limited to 32k")]
    [InlineData("access_log a.log missing;", "unknown log format")]
    [InlineData("access_log off; access_log a.log;", "already off")]
    public void Reports_mistakes(string server, string message)
    {
        Build($"http {{ server {{ {server} }} }}", out List<string> errors);
        Assert.Contains(errors, e => e.Contains(message, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("$nothing", "unknown variable")]
    [InlineData("a $", "not followed by a variable name")]
    [InlineData("${host", "not followed by a variable name")]
    public void Reports_bad_log_formats(string format, string message)
    {
        Assert.Null(LogFormat.Compile(format, LogEscaping.Text, out string? error));
        Assert.Contains(message, error, StringComparison.Ordinal);
    }
}
