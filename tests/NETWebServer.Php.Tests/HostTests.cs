using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Core;
using NETWebServer.Logging;
using NETWebServer.Net;
using NETWebServer.Php.Contracts;
using NETWebServer.PhpHost;

namespace NETWebServer.Php.Tests;

/// <summary>
/// The program that runs PHP. Tests with a real PHP need its path in NWS_TEST_PHP: <c>php-cgi.exe</c>
/// on Windows, <c>php-fpm</c> or <c>php-cgi</c> on Linux.
/// </summary>
public sealed class HostTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("nws-host-").FullName;
    private readonly List<string> _messages = [];

    private static string? Php => Environment.GetEnvironmentVariable("NWS_TEST_PHP");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private PhpPool Pool(string settings = "", string? binary = null)
    {
        string name = $"t{Guid.NewGuid():N}"[..12];
        (IReadOnlyDictionary<string, PhpPool> pools, IReadOnlyList<ConfigProblem> errors) = ContractTests.Load(
            $"php_pool {name} {{ {(binary is null ? "" : $"binary \"{binary.Replace('\\', '/')}\";")} data \"{_folder.Replace('\\', '/')}\"; sockets \"{_folder.Replace('\\', '/')}/run\"; {settings} }}", PhpMode.Development);
        Assert.Empty(errors);
        PhpPool pool = pools[name];
        Directory.CreateDirectory(PhpProgram.Temporary(pool));
        Directory.CreateDirectory(PhpProgram.Sessions(pool));
        Directory.CreateDirectory(pool.SocketFolder);
        return pool;
    }

    private ErrorLog Log() => new(null, LogLevel.Notice, fallback: m =>
    {
        lock (_messages)
        {
            _messages.Add(m);
        }
    });

    private static async Task WaitForAsync(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), what);
            await Task.Delay(20);
        }
    }

    [Theory]
    [InlineData("-c a", "--pool and -c are needed")]
    [InlineData("--pool a", "--pool and -c are needed")]
    [InlineData("--pool a -c", "needs a value")]
    [InlineData("--pool a -c b --dev -t", "choose only one")]
    [InlineData("--pool a -c b --root", "unknown option")]
    public void Checks_the_command_line(string line, string expected)
    {
        Assert.Null(HostOptions.Parse(line.Split(' '), out string? error));
        Assert.Contains(expected, error!, StringComparison.Ordinal);
    }

    [Fact]
    public void Knows_when_a_version_of_php_ends()
    {
        static bool IsOld(string version, int year) => new PhpProgram("", Version.Parse(version), false, "", []).IsOutdated(new DateOnly(year, 6, 1));
        Assert.True(IsOld("7.4.33", 2026));
        Assert.False(IsOld("8.3.1", 2026));
        Assert.True(IsOld("8.3.1", 2028));
        Assert.False(IsOld("9.0.0", 2030));
    }

    [Fact]
    public void Settings_that_keep_a_pool_safe_are_always_there()
    {
        PhpPool pool = Pool("php_value display_errors On; memory_limit 64m;");
        var settings = PhpProgram.Settings(pool).ToDictionary();
        Assert.Equal("0", settings["cgi.fix_pathinfo"]);
        Assert.Equal("67108864", settings["memory_limit"]);
        Assert.Equal(PhpProgram.Temporary(pool), settings["upload_tmp_dir"]);
        Assert.Equal(PhpProgram.Sessions(pool), settings["session.save_path"]);

    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void Settings_for_php_fpm()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "PHP-FPM is not made for Windows.");
        PhpPool pool = Pool("php_value display_errors On; memory_limit 64m;");
        string manager = ManagerSlot.Describe(pool);
        Assert.Contains("\nlisten.mode = 0660\n", manager, StringComparison.Ordinal);
        Assert.Contains("\nsecurity.limit_extensions = .php\n", manager, StringComparison.Ordinal);
        Assert.Contains("\nclear_env = yes\n", manager, StringComparison.Ordinal);
        Assert.Contains("php_value[display_errors] = \"On\"\n", manager, StringComparison.Ordinal);
        Assert.Contains("php_admin_value[memory_limit] = \"67108864\"\n", manager, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_program_that_is_not_php_is_refused()
    {
        string program = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "where.exe") : "/bin/true";
        PhpException error = await Assert.ThrowsAsync<PhpException>(() => PhpProgram.FindAsync(Pool(binary: program)));
        Assert.Contains("ended with code", error.Message, StringComparison.Ordinal);
        error = await Assert.ThrowsAsync<PhpException>(() => PhpProgram.FindAsync(Pool(binary: Path.Combine(_folder, "nothing"))));
        Assert.Contains("there is no", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_worker_that_cannot_run_is_not_started_all_the_time()
    {
        string program = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "where.exe") : "/bin/false";
        var plan = new WorkerPlan(Pool("workers 2;"), new PhpProgram(program, new Version(8, 5), false, "", []));
        using var supervisor = new Supervisor(plan, Log());
        supervisor.Start();
        await Task.Delay(2000);
        PoolStatus status = supervisor.Status;
        Assert.InRange(status.Crashes, 2, 16);
        Assert.Contains(_messages, m => m.Contains("the next one starts in", StringComparison.Ordinal));
        await supervisor.StopAsync(TimeSpan.FromSeconds(5)).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Answers_what_the_web_server_asks()
    {
        PhpPool pool = Pool();
        int reloads = 0;
        var status = new PoolStatus(4, 3, 2, 1, 5);
        using var server = new StatusServer(pool, () => status, () => Interlocked.Increment(ref reloads));
        Assert.Equal(status, await AskAsync(pool, PoolRequest.Status));
        Assert.Equal(0, reloads);
        Assert.Equal(status, await AskAsync(pool, PoolRequest.Reload));
        Assert.Equal(1, reloads);

        // Anything else gets no answer, and does no harm.
        await AskAsync(pool, (byte)'X');
        Assert.Equal(1, reloads);
        Assert.Equal(status, await AskAsync(pool, PoolRequest.Status));
    }

    [Fact]
    public async Task Runs_php_and_loses_nothing_while_workers_change()
    {
        Assert.SkipUnless(Php is not null, "Set NWS_TEST_PHP to the path of PHP.");
        string script = Path.Combine(_folder, "test.php");
        File.WriteAllText(script, """
            <?php
            if ($_GET['do'] === 'env') { echo ini_get('memory_limit'), '|', ini_get('cgi.fix_pathinfo'), '|', getenv('NWS_TEST_PHP') === false ? 'clean' : 'leaked', '|', file_get_contents('php://input'); }
            else { usleep(2000); echo 'ok'; }
            """);
        PhpPool pool = Pool("workers 3; max_requests 10; memory_limit 48m;", Php);
        var plan = new WorkerPlan(pool, await PhpProgram.FindAsync(pool));
        using var supervisor = new Supervisor(plan, Log());
        supervisor.Start();
        Assert.True(await supervisor.WaitForSocketAsync(TimeSpan.FromSeconds(20)));
        Assert.EndsWith("50331648|0|clean|body", await RequestAsync(pool, script, "do=env", "body"), StringComparison.Ordinal);

        int left = 600;
        Task[] clients = [.. Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
        {
            while (Interlocked.Decrement(ref left) >= 0)
            {
                Assert.EndsWith("ok", await RequestAsync(pool, script, "do=x", ""), StringComparison.Ordinal);
            }
        }))];
        await Task.Delay(300);
        Assert.True(await supervisor.ReloadAsync(plan with { Pool = pool with { MaxRequests = 11 } }));
        await Task.WhenAll(clients);
        Assert.Empty(_messages);
        Assert.Equal(0, supervisor.Status.Crashes);
        await WaitForAsync(() => supervisor.Status.Running == 3, "three workers run again");
        await supervisor.StopAsync(TimeSpan.FromSeconds(20)).WaitAsync(TimeSpan.FromSeconds(25));
        Assert.Equal(0, supervisor.Status.Running);
    }

    // --- A small client ---

    private static async Task<Transport> ConnectAsync(string pipe, string socket)
    {
        if (OperatingSystem.IsWindows())
        {
            using var self = WindowsIdentity.GetCurrent();
            (PipeTransport? transport, Platform.PipeError error) = await PipeTransport.ConnectAsync(new PipeEndPoint(pipe, [self.User!.Value]), 10_000);
            return transport ?? throw new IOException($"{pipe}: {error}");
        }

        using var timers = new TimerWheel(tickMs: 20);
        (Socket? connected, SocketError failure) = await Connector.ConnectAsync(new UnixDomainSocketEndPoint(socket), timers, 10_000);
        return new SocketTransport(connected ?? throw new IOException($"{socket}: {failure}"));
    }

    private static async Task<byte[]> ExchangeAsync(string pipe, string socket, byte[] request, Func<byte[], bool> isComplete)
    {
        using Transport transport = await ConnectAsync(pipe, socket);
        Assert.True((await transport.SendAsync(request)).Ok);
        var all = new MemoryStream();
        byte[] buffer = new byte[4096];
        while (!isComplete(all.ToArray()) && await transport.ReceiveAsync(buffer) is { Ok: true, Bytes: > 0 } result)
        {
            all.Write(buffer, 0, result.Bytes);
        }

        return all.ToArray();
    }

    private static async Task<PoolStatus> AskAsync(PhpPool pool, byte request) =>
        PoolStatus.TryParse(await ExchangeAsync(pool.StatusPipe, pool.StatusSocket, [request], a => a.Contains((byte)'\n')), out PoolStatus status) ? status : default;

    /// <summary>One FastCGI request. Returns the output of the script with its headers.</summary>
    private static async Task<string> RequestAsync(PhpPool pool, string script, string query, string body)
    {
        var parameters = new MemoryStream();
        foreach ((string name, string value) in new (string, string)[]
        {
            ("SCRIPT_FILENAME", script), ("SCRIPT_NAME", "/test.php"), ("REQUEST_METHOD", "POST"), ("QUERY_STRING", query), ("CONTENT_TYPE", "text/plain"),
            ("CONTENT_LENGTH", $"{body.Length}"), ("REDIRECT_STATUS", "200"), ("SERVER_PROTOCOL", "HTTP/1.1"), ("GATEWAY_INTERFACE", "CGI/1.1"),
        })
        {
            byte[] sizes = new byte[8];
            BinaryPrimitives.WriteUInt32BigEndian(sizes, (uint)name.Length | 0x80000000);
            BinaryPrimitives.WriteUInt32BigEndian(sizes.AsSpan(4), (uint)value.Length | 0x80000000);
            parameters.Write(sizes);
            parameters.Write(Encoding.ASCII.GetBytes(name + value));
        }

        byte[] request = [.. Record(1, [0, 1, 0, 0, 0, 0, 0, 0]), .. Record(4, parameters.ToArray()), .. Record(4, []), .. Record(5, Encoding.ASCII.GetBytes(body)), .. body.Length > 0 ? Record(5, []) : []];
        byte[] answer = await ExchangeAsync($"{pool.Pipe}", pool.Socket, request, a => Output(a).IsComplete);
        (string text, bool isComplete) = Output(answer);
        Assert.True(isComplete, $"the answer has no end: {text}");
        return text;
    }

    private static byte[] Record(byte type, byte[] content) => [1, type, 0, 1, (byte)(content.Length >> 8), (byte)content.Length, 0, 0, .. content];

    private static (string Text, bool IsComplete) Output(byte[] records)
    {
        var text = new StringBuilder();
        int at = 0;
        while (at + 8 <= records.Length)
        {
            int length = BinaryPrimitives.ReadUInt16BigEndian(records.AsSpan(at + 4));
            if (records[at + 1] == 3)
            {
                return (text.ToString(), true);
            }

            if (at + 8 + length > records.Length)
            {
                break;
            }

            text.Append(Encoding.UTF8.GetString(records, at + 8, length));
            at += 8 + length + records[at + 6];
        }

        return (text.ToString(), false);
    }
}
