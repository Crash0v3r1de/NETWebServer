using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Php.Contracts;

namespace NETWebServer.Php.Tests;

/// <summary>What the web server and the PHP host agree on.</summary>
public sealed class ContractTests
{
    internal static (IReadOnlyDictionary<string, PhpPool> Pools, IReadOnlyList<ConfigProblem> Errors) Load(string text, PhpMode? forced = null, string file = "app.conf")
    {
        string folder = Directory.CreateTempSubdirectory("nws-php-").FullName;
        try
        {
            string path = Path.Combine(folder, file);
            File.WriteAllText(path, text);
            ConfigDocument document = ConfigDocument.Load(path, folder);
            ConfigResult result = new ConfigBinder(PhpPoolSettings.Directives).Bind(document);
            var errors = result.Errors.ToList();
            return (PhpPool.ReadAll(result.Root, document, errors, forced), errors);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Reads_a_pool()
    {
        string php = OperatingSystem.IsWindows() ? "C:/php/php-cgi.exe" : "/usr/sbin/php-fpm";
        (IReadOnlyDictionary<string, PhpPool> pools, IReadOnlyList<ConfigProblem> errors) = Load(
            $"php_mode managed; php_pool app {{ binary {php}; workers 3; max_requests 9; memory_limit 64m; queue 7 timeout=5s; php_value display_errors On; php_value display_errors Off; data data; }}");
        Assert.Empty(errors);
        PhpPool pool = pools["app"];
        Assert.Equal(PhpMode.Managed, pool.Mode);
        Assert.Equal(Path.GetFullPath(php), pool.Binary);
        Assert.Equal((3, 9, 64L << 20, 7, TimeSpan.FromSeconds(5)), (pool.Workers, pool.MaxRequests, pool.MemoryLimit, pool.Queue, pool.QueueTimeout));
        Assert.Equal("Off", Assert.Single(pool.Values).Value);
        Assert.Equal("data", Path.GetFileName(pool.Data));
        Assert.Equal(OperatingSystem.IsWindows() ? @"NT SERVICE\NETWebServerPhp-app" : "netwebserver-php-app", pool.Account);
    }

    [Fact]
    public void A_pool_can_have_its_own_mode()
    {
        (IReadOnlyDictionary<string, PhpPool> pools, IReadOnlyList<ConfigProblem> errors) = Load("php_mode managed; php_pool app { } php_pool other { mode standalone; server 127.0.0.1:9000; }");
        Assert.Empty(errors);
        Assert.Equal(PhpMode.Standalone, pools["other"].Mode);
        Assert.Equal("127.0.0.1:9000", pools["other"].Server);
    }

    [Theory]
    [InlineData("php_mode maybe;", "must be \"standalone\"")]
    [InlineData("php_pool App { server a:1; }", "cannot name a php_pool")]
    [InlineData("php_pool a-name-of-16-abc { server a:1; }", "cannot name a php_pool")]
    [InlineData("php_pool ../app { server a:1; }", "cannot name a php_pool")]
    [InlineData("php_pool app { }", "needs \"server\"")]
    [InlineData("php_pool app { server a:1; } php_pool app { server a:1; }", "exists already")]
    [InlineData("php_mode managed; php_pool other { }", "needs a file of its own")]
    [InlineData("php_pool app { server a:1; binary php-cgi; }", "needs an absolute path")]
    [InlineData("php_pool app { server a:1; workers 0; }", "workers")]
    [InlineData("php_pool app { server a:1; workers 201; }", "workers")]
    [InlineData("php_pool app { server a:1; memory_limit 1m; }", "memory_limit")]
    [InlineData("php_pool app { server a:1; queue 1 timeout=0; }", "invalid parameter")]
    [InlineData("php_pool app { server a:1; php_value memory_limit 1; }", "of the pool instead")]
    [InlineData("php_pool app { server a:1; php_value cgi.fix_pathinfo 1; }", "cannot be changed")]
    [InlineData("php_pool app { server a:1; php_value security.limit_extensions .jpg; }", "cannot be changed")]
    [InlineData("php_pool app { server a:1; php_value \"a]=1\" 1; }", "is not the name of a PHP setting")]
    [InlineData("php_pool app { server a:1; php_value a 'x\"y'; }", "cannot have quotation marks")]
    [InlineData("php_pool app { server a:1; php_value a \"x\\ny\"; }", "cannot have quotation marks")]
    [InlineData("php_pool app { server a:1; php_value a 'x\\\\'; }", "end with a backslash")]
    public void Reports_errors(string text, string expected) =>
        Assert.Contains(expected, Assert.Single(Load(text).Errors).ToString(), StringComparison.Ordinal);

    [Fact]
    public void A_status_survives_the_way()
    {
        var status = new PoolStatus(200, 199, long.MaxValue, long.MaxValue, long.MaxValue);
        byte[] bytes = status.ToBytes();
        Assert.InRange(bytes.Length, 1, PoolStatus.MaxBytes);
        Assert.True(PoolStatus.TryParse(bytes, out PoolStatus back));
        Assert.Equal(status, back);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("1 2 3 4 5 6")]
    [InlineData("1 2 3 4 5\n")]
    [InlineData("1 2 3 4 5 6 7\n")]
    [InlineData("2 2 3 4 5 6\n")]
    [InlineData("1 -2 3 4 5 6\n")]
    [InlineData("1 +2 3 4 5 6\n")]
    [InlineData("1  2 3 4 5 6\n")]
    [InlineData("1 2 3 4 5 6 \n")]
    [InlineData("1 2 3 4 5 6\r\n")]
    [InlineData("1 2 3 4 5 6\n1 2 3 4 5 6\n")]
    [InlineData("1 2147483648 3 4 5 6\n")]
    [InlineData("1 2 3 4 5 9223372036854775808\n")]
    [InlineData("1 2 3 4 5 0x6\n")]
    public void An_inexact_status_is_refused(string message) => Assert.False(PoolStatus.TryParse(Encoding.UTF8.GetBytes(message), out _));

    [Fact]
    public void Random_bytes_never_break_the_status()
    {
        var random = new Random(1);
        byte[] letters = "0123456789 \n-+\0x"u8.ToArray();
        for (int i = 0; i < 200_000; i++)
        {
            byte[] message = new byte[random.Next(PoolStatus.MaxBytes + 10)];
            for (int j = 0; j < message.Length; j++)
            {
                message[j] = letters[random.Next(letters.Length)];
            }

            if (PoolStatus.TryParse(message, out PoolStatus status))
            {
                Assert.True(status is { Workers: >= 0, Running: >= 0, Started: >= 0, Crashes: >= 0, Memory: >= 0 });
            }
        }
    }
}
