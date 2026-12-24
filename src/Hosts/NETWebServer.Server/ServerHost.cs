using System.Runtime.InteropServices;
using NETWebServer.Configuration;
using NETWebServer.Core;
using NETWebServer.Logging;
using NETWebServer.Platform;

namespace NETWebServer.Server;

/// <summary>Starts the server's parts in order, waits for a stop signal, and stops them in reverse.</summary>
internal sealed class ServerHost : IDisposable
{
    private readonly ServerConfig _config;
    private readonly LogPump _logs;
    private readonly ErrorLog _log;
    private readonly TimerWheel _timers;
    private readonly ServiceNotifier _service = new();
    private readonly ManualResetEventSlim _stop = new(false);

    private ServerHost(ServerConfig config, LogOutput errorOutput)
    {
        _config = config;
        Budget = new MemoryBudget(config.Main.MemoryBudget!.Value);
        _logs = new LogPump(Budget);
        LogChannel channel = _logs.Open(errorOutput, LogOverflow.Drop, immediate: true);
        _log = new ErrorLog(channel, config.Main.ErrorLogLevel, fallback: Console.Error.Write);
        _logs.OnWriteFailed = (failed, e) =>
        {
            // The failing log cannot report its own failure.
            if (failed != channel)
            {
                _log.Write(LogLevel.Error, LogEvent.LogWriteFailed, $"cannot write to \"{failed.Name}\"", e);
            }
            else if (failed.FailedWrites == 1)
            {
                Console.Error.WriteLine($"netwebserver: cannot write to \"{failed.Name}\": {e.Message}");
            }
        };
        _timers = new TimerWheel(onError: e => _log.Write(LogLevel.Critical, LogEvent.UnhandledError, "a timer failed", e));
        _timers.EverySecond(_log.ReportSuppressed);
    }

    private MemoryBudget Budget { get; }

    public static int Run(ServerConfig config)
    {
        LogOutput output;
        try
        {
            output = config.Main.LogToConsole ? new ConsoleLogOutput() : new FileLogOutput(DefaultLog(config));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"netwebserver: [emerg] cannot open the error log: {e.Message}");
            return 1;
        }

        using var host = new ServerHost(config, output);
        return host.Run();
    }

    public void Dispose()
    {
        _timers.Dispose();
        _logs.Dispose();
        _stop.Dispose();
    }

    private static string DefaultLog(ServerConfig config)
    {
        string path = config.Main.ErrorLogPath ?? config.Result.Document.ResolvePath(Path.Combine("logs", "error.log"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    private int Run()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            _log.Write(LogLevel.Emergency, LogEvent.UnhandledError, $"unhandled error, the server is stopping: {e.ExceptionObject}");
            _logs.Dispose();
        };

        _log.Write(LogLevel.Notice, LogEvent.Starting, $"NETWebServer {Program.Version} starting on {SystemInfo.Description}");
        foreach (ConfigProblem warning in _config.Result.Warnings)
        {
            _log.Write(LogLevel.Warning, LogEvent.ConfigurationWarning, warning.ToString());
        }

        CheckPlatform();

        PosixSignalRegistration[] signals =
        [
            PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop),
            PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop),
            PosixSignalRegistration.Create(PosixSignal.SIGQUIT, Stop),
            PosixSignalRegistration.Create(PosixSignal.SIGHUP, c =>
            {
                // Without a handler this signal would end the process.
                c.Cancel = true;
                _log.Write(LogLevel.Warning, LogEvent.None, "reload is not available in this version; the configuration was not changed");
            }),
        ];

        try
        {
            if (!WritePidFile())
            {
                return 1;
            }

            _log.Write(LogLevel.Notice, LogEvent.Started, "started");
            _service.Ready();
            _stop.Wait();
            _service.Stopping();
            _log.Write(LogLevel.Notice, LogEvent.Stopping, "stopping");
            return 0;
        }
        finally
        {
            DeletePidFile();
            foreach (PosixSignalRegistration signal in signals)
            {
                signal.Dispose();
            }

            _log.Write(LogLevel.Notice, LogEvent.Stopped, "stopped");
        }
    }

    private void Stop(PosixSignalContext context)
    {
        // Cancelling the default action lets Run() finish and flush the logs.
        context.Cancel = true;
        _stop.Set();
    }

    private void CheckPlatform()
    {
        if (!SystemInfo.HasTls13)
        {
            _log.Write(LogLevel.Notice, LogEvent.PlatformLimit, "TLS 1.3 and HTTP/3 are not available on this version of Windows");
        }

        // Each connection needs a file descriptor, and proxying will need a second one.
        if (SystemInfo.OpenFileLimit is { } limit && limit < _config.Main.Connections!.Value + 64L)
        {
            _log.Write(
                LogLevel.Warning,
                LogEvent.PlatformLimit,
                $"worker_connections is {_config.Main.Connections} but the system allows only {limit} open files; raise LimitNOFILE or ulimit -n");
        }
    }

    private bool WritePidFile()
    {
        if (_config.Main.PidFile is not { } path)
        {
            return true;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, $"{Environment.ProcessId}\n");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Write(LogLevel.Emergency, LogEvent.None, $"cannot write the pid file \"{path}\"", e);
            return false;
        }
    }

    private void DeletePidFile()
    {
        if (_config.Main.PidFile is { } path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log.Write(LogLevel.Warning, LogEvent.None, $"cannot delete the pid file \"{path}\"", e);
            }
        }
    }
}
