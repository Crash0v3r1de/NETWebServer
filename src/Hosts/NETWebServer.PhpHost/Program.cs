using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading.Channels;
using NETWebServer.Configuration;
using NETWebServer.Logging;
using NETWebServer.Php.Contracts;
using NETWebServer.Platform;

namespace NETWebServer.PhpHost;

internal static class Program
{
    private const int UsageError = 2;
    private static readonly TimeSpan StopPatience = TimeSpan.FromSeconds(25);

    private enum Order
    {
        /// <summary>Use the file if it has changed.</summary>
        Check,

        /// <summary>Replace the workers in any case, for example after an update of PHP.</summary>
        Reload,

        Stop,
    }

    private static string Version { get; } =
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    private static int Main(string[] args)
    {
        if (args is ["-v"] or ["-h"] or ["--help"])
        {
            Console.WriteLine(args[0] == "-v" ? $"NETWebServer PHP host {Version} ({SystemInfo.Description})" : HostOptions.Usage);
            return 0;
        }

        if (HostOptions.Parse(args, out string? error) is not { } options)
        {
            Console.Error.WriteLine($"netwebserver-php-host: {error}");
            Console.Error.WriteLine(HostOptions.Usage);
            return UsageError;
        }

        if (options.IsService && OperatingSystem.IsWindows())
        {
            return RunAsService(options);
        }

        return RunAsync(options, null).GetAwaiter().GetResult();
    }

    [SupportedOSPlatform("windows")]
    private static int RunAsService(HostOptions options)
    {
        // Only to report problems before the pool's own log is open.
        string name = PhpPool.IsName(options.Pool) ? $"NETWebServerPhp-{options.Pool}" : "NETWebServerPhp";
        int result = 1;
        try
        {
            WindowsService.Run(name, service => result = RunAsync(options, service).GetAwaiter().GetResult());
            return result;
        }
        catch (Win32Exception e)
        {
            Console.Error.WriteLine($"netwebserver-php-host: --service is only for the Windows service manager: {e.Message}");
            return UsageError;
        }
    }

    private static async Task<int> RunAsync(HostOptions options, WindowsService? service)
    {
        void Fail(string message)
        {
            Console.Error.WriteLine($"netwebserver-php-host: [emerg] {message}");
            if (service is not null && OperatingSystem.IsWindows())
            {
                WindowsService.WriteEvent($"NETWebServerPhp-{options.Pool}", message);
            }
        }

        (PhpPool? pool, byte[] fingerprint, string? problem) = Load(options);
        problem ??= CheckAccount(options, pool!);
        if (problem is not null)
        {
            Fail(problem);
            return 1;
        }

        // Without a console, nothing else could ask it to stop before it is ready.
        var orders = Channel.CreateUnbounded<Order>();
        var signals = new List<PosixSignalRegistration>();
        if (service is not null && OperatingSystem.IsWindows())
        {
            service.StopRequested = () => orders.Writer.TryWrite(Order.Stop);
            service.ReloadRequested = () => orders.Writer.TryWrite(Order.Reload);
        }
        else
        {
            foreach (PosixSignal signal in (ReadOnlySpan<PosixSignal>)[PosixSignal.SIGINT, PosixSignal.SIGTERM, PosixSignal.SIGQUIT, PosixSignal.SIGHUP])
            {
                Order order = signal == PosixSignal.SIGHUP && !OperatingSystem.IsWindows() ? Order.Reload : Order.Stop;
                signals.Add(PosixSignalRegistration.Create(signal, c =>
                {
                    c.Cancel = true;
                    orders.Writer.TryWrite(order);
                }));
            }
        }

        try
        {
            CreateFolder(pool!.Data, forWebServer: true);
            CreateFolder(Path.Combine(pool.Data, "log"), forWebServer: true);
            CreateFolder(PhpProgram.Temporary(pool), forWebServer: false);
            CreateFolder(PhpProgram.Sessions(pool), forWebServer: false);

            var plan = new WorkerPlan(pool, await PhpProgram.FindAsync(pool).ConfigureAwait(false));
            if (options.IsTest)
            {
                foreach (string message in plan.Php.Messages)
                {
                    Console.Error.WriteLine($"netwebserver-php-host: [warn] {message}");
                }

                Console.Error.WriteLine($"netwebserver-php-host: pool \"{pool.Name}\" is ready to run {plan.Php.Description} from {plan.Php.Path}");
                return 0;
            }

            using var pump = new LogPump();
            LogChannel channel = options.IsDevelopment
                ? pump.Open(new ConsoleLogOutput(), LogOverflow.Drop, immediate: true)
                : pump.Open(new FileLogOutput(Path.Combine(pool.Data, "log", "pool.log"), new LogRotation(10 << 20, false, 5, false)), LogOverflow.Drop, immediate: true);
            var log = new ErrorLog(channel, LogLevel.Notice);
            await using var repeats = new Timer(_ => log.ReportSuppressed(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
            return await ServeAsync(options, plan, fingerprint, log, orders, new ServiceNotifier(service), Fail).ConfigureAwait(false);
        }
        catch (Exception e) when (e is PhpException or IOException or UnauthorizedAccessException)
        {
            Fail(e.Message);
            return 1;
        }
        finally
        {
            signals.ForEach(s => s.Dispose());
        }
    }

    private static async Task<int> ServeAsync(HostOptions options, WorkerPlan plan, byte[] fingerprint, ErrorLog log, Channel<Order> orders, ServiceNotifier service, Action<string> fail)
    {
        PhpPool pool = plan.Pool;
        using var supervisor = new Supervisor(plan, log);
        StatusServer status;
        try
        {
            supervisor.Start();
            status = new StatusServer(pool, () => supervisor.Status, () => orders.Writer.TryWrite(Order.Check));
        }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException)
        {
            string problem = $"cannot open the pipe or socket of pool \"{pool.Name}\", perhaps because it runs already: {e.Message}";
            log.Write(LogLevel.Emergency, LogEvent.PoolFailed, problem);
            fail(problem);
            return 1;
        }

        using (status)
        {
            if (!await supervisor.WaitForSocketAsync(StopPatience).ConfigureAwait(false))
            {
                string problem = $"PHP-FPM does not run; the reason is in \"{Path.Combine(pool.Data, "log", "pool.log")}\"";
                log.Write(LogLevel.Emergency, LogEvent.PoolFailed, problem);
                fail(problem);
                await supervisor.StopAsync(TimeSpan.Zero).ConfigureAwait(false);
                return 1;
            }

            Announce(plan, log);
            if (options.IsDevelopment)
            {
                log.Write(LogLevel.Warning, LogEvent.ConfigurationWarning, "development mode: PHP runs under your own account; never use this for a site that others can reach");
            }

            service.Ready();
            await foreach (Order order in orders.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (order == Order.Stop)
                {
                    break;
                }

                fingerprint = await ReloadAsync(options, supervisor, fingerprint, order == Order.Reload, log).ConfigureAwait(false);
            }

            service.Stopping(StopPatience + TimeSpan.FromSeconds(10));
            log.Write(LogLevel.Notice, LogEvent.Stopping, "stopping after the requests in progress");
            await supervisor.StopAsync(StopPatience).ConfigureAwait(false);
        }

        log.Write(LogLevel.Notice, LogEvent.PoolStopped, "stopped");
        return 0;
    }

    /// <returns>The version of the file that is in use now.</returns>
    private static async Task<byte[]> ReloadAsync(HostOptions options, Supervisor supervisor, byte[] current, bool always, ErrorLog log)
    {
        (PhpPool? pool, byte[] fingerprint, string? problem) = Load(options);
        if (problem is null && !always && fingerprint.AsSpan().SequenceEqual(current))
        {
            return current;
        }

        problem ??= CheckAccount(options, pool!);
        if (problem is null)
        {
            try
            {
                var plan = new WorkerPlan(pool!, await PhpProgram.FindAsync(pool!).ConfigureAwait(false));
                if (await supervisor.ReloadAsync(plan).ConfigureAwait(false))
                {
                    log.Write(LogLevel.Notice, LogEvent.PoolReloaded, "all workers were replaced");
                    Announce(plan, log);
                    return fingerprint;
                }

                problem = "the new workers do not run";
            }
            catch (Exception e) when (e is PhpException or IOException or UnauthorizedAccessException or Win32Exception)
            {
                problem = e.Message;
            }
        }

        log.Write(LogLevel.Error, LogEvent.PoolFailed, $"the pool keeps its old settings: {problem}");

        // Not again until the file changes once more.
        return problem is not null && fingerprint.Length > 0 ? fingerprint : current;
    }

    private static void Announce(WorkerPlan plan, ErrorLog log)
    {
        log.Write(LogLevel.Notice, LogEvent.PoolStarted,
            $"pool \"{plan.Pool.Name}\": {plan.Pool.Workers} workers, {plan.Pool.MemoryLimit >> 20} MB for each script, {plan.Php.Description}, {plan.Php.Path}");
        foreach (string message in plan.Php.Messages)
        {
            log.Write(LogLevel.Warning, LogEvent.WorkerMessage, message);
        }

        if (plan.Php.IsOutdated(DateOnly.FromDateTime(DateTime.UtcNow)))
        {
            log.Write(LogLevel.Warning, LogEvent.PlatformLimit, $"the PHP project no longer fixes security problems in PHP {plan.Php.Version.Major}.{plan.Php.Version.Minor}; use a newer one, unless your distribution still does");
        }
    }

    private static (PhpPool? Pool, byte[] Fingerprint, string? Problem) Load(HostOptions options)
    {
        // The file of a pool does not say whether it is managed. That it is started here does.
        PhpMode mode = options.IsDevelopment ? PhpMode.Development : PhpMode.Managed;
        byte[] fingerprint = [];
        try
        {
            ConfigDocument document = ConfigDocument.Load(options.ConfigPath, options.Prefix);
            fingerprint = [.. document.Files.SelectMany(f => f.ToBytes())];
            ConfigResult result = new ConfigBinder(PhpPoolSettings.Directives).Bind(document);
            var errors = result.Errors.ToList();
            IReadOnlyDictionary<string, PhpPool> pools = PhpPool.ReadAll(result.Root, document, errors, mode);
            if (errors.Count > 0)
            {
                return (null, fingerprint, string.Join('\n', errors));
            }

            if (!pools.TryGetValue(options.Pool, out PhpPool? pool))
            {
                return (null, fingerprint, $"there is no php_pool \"{options.Pool}\" in \"{options.ConfigPath}\"");
            }

            return (pool with { Mode = mode }, fingerprint, null);
        }
        catch (ConfigException e)
        {
            return (null, fingerprint, e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (null, fingerprint, e.Message);
        }
    }

    /// <summary>PHP runs the code of others, so the account matters more than anything else here.</summary>
    private static string? CheckAccount(HostOptions options, PhpPool pool)
    {
        if (Environment.IsPrivilegedProcess && !options.IsTest)
        {
            return "this never runs as root or administrator, because every PHP script would have the same rights";
        }

        if (options.IsDevelopment || options.IsTest)
        {
            return null;
        }

        bool isRight;
        string name = Environment.UserName;
        if (OperatingSystem.IsWindows())
        {
            using var self = WindowsIdentity.GetCurrent();
            name = self.Name;
            isRight = self.User is { } user && user == ServiceAccount.Find(pool.Account);
        }
        else
        {
            isRight = name == pool.Account;
        }

        if (isRight)
        {
            return IsolationCheck.Run(options) is { } leak
                ? $"pool \"{pool.Name}\" does not start, because it is not separated from the web server: {leak}; repair the permissions with the script in tools"
                : null;
        }

        return $"pool \"{pool.Name}\" belongs to the account \"{pool.Account}\", but this runs as \"{name}\"; set it up with the script in tools, or use --dev on a computer for development";
    }

    private static void CreateFolder(string folder, bool forWebServer)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            // The web server is in the group of the pool, but sessions are not its business. No other pool may look in.
            const UnixFileMode Own = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(folder, forWebServer ? Own | UnixFileMode.GroupRead | UnixFileMode.GroupExecute : Own);
        }
    }
}
