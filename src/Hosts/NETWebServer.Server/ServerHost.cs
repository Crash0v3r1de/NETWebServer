using System.Net.Sockets;
using NETWebServer.Configuration;
using NETWebServer.Core;
using NETWebServer.Http;
using NETWebServer.Http.Server;
using NETWebServer.Logging;
using NETWebServer.Net;
using NETWebServer.Platform;

namespace NETWebServer.Server;

/// <summary>Starts the server's parts in order, waits for a stop signal, and stops them in reverse.</summary>
internal sealed class ServerHost : IDisposable, IListenerEvents
{
    private const int MaintenanceSeconds = 10;

    private readonly ServerConfig _config;
    private readonly Signals _signals;
    private readonly MemoryBudget _budget;
    private readonly LogPump _logs;
    private readonly ErrorLog _log;
    private readonly Dictionary<string, LogChannel> _channels = new(LogFiles.Comparer);
    private readonly TimerWheel _timers;
    private readonly BufferPool _buffers;
    private readonly ServiceNotifier _service = new();
    private readonly List<Listener> _listeners = [];
    private ConnectionTable? _connections;
    private int _seconds;
    private long _reportedDrops;

    private ServerHost(ServerConfig config, Signals signals, LogOutput errorOutput)
    {
        _config = config;
        _signals = signals;
        _budget = new MemoryBudget(config.Main.MemoryBudget!.Value);
        _buffers = new BufferPool(_budget);
        _logs = new LogPump(_budget);
        LogChannel channel = _logs.Open(errorOutput, LogOverflow.Drop, immediate: true);
        if (errorOutput is FileLogOutput)
        {
            _channels.Add(LogFiles.Identity(errorOutput.Name), channel);
        }

        _log = new ErrorLog(channel, config.Main.ErrorLogLevel, fallback: Console.Error.Write);
        _logs.OnWriteFailed = (failed, e) =>
        {
            // The failing log cannot report its own failure.
            if (failed != channel)
            {
                _log.Write(LogLevel.Error, LogEvent.LogWriteFailed, $"problem with \"{failed.Name}\"", e);
            }
            else
            {
                Console.Error.WriteLine($"netwebserver: problem with \"{failed.Name}\": {e.Message}");
            }
        };
        _timers = new TimerWheel(onError: e => _log.Write(LogLevel.Critical, LogEvent.UnhandledError, "a timer failed", e));
    }

    public static int Run(ServerConfig config, Signals signals)
    {
        LogOutput output;
        try
        {
            output = config.Main.LogToConsole
                ? new ConsoleLogOutput()
                : OpenFile(config.Main.ErrorLogPath ?? config.Result.Document.ResolvePath(Path.Combine("logs", "error.log")), config);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"netwebserver: [emerg] cannot open the error log: {e.Message}");
            return 1;
        }

        using var host = new ServerHost(config, signals, output);
        return host.Run();
    }

    public void Dispose()
    {
        _timers.Dispose();
        _logs.Dispose();
    }

    void IListenerEvents.Refused(ClientAddress client, Refusal reason)
    {
        (LogEvent id, string text) = reason switch
        {
            Refusal.TotalLimit => (LogEvent.ConnectionRefusedLimit, "worker_connections is reached"),
            Refusal.ClientLimit => (LogEvent.ConnectionRefusedLimit, "connections_per_client is reached"),
            _ => (LogEvent.ConnectionRefusedMemory, "the memory budget is nearly used up"),
        };
        if (_log.IsEnabled(LogLevel.Warning))
        {
            _log.Write(LogLevel.Warning, id, $"refused a connection from {client.ToIPAddress()}: {text}");
        }
    }

    void IListenerEvents.AcceptFailed(Exception error) =>
        _log.Write(LogLevel.Error, LogEvent.AcceptFailed, "cannot accept a connection", error);

    private static FileLogOutput OpenFile(string path, ServerConfig config)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new FileLogOutput(path, config.Main.LogRotation);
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
        try
        {
            if (!StartHttp() || !WritePidFile())
            {
                return 1;
            }

            _timers.EverySecond(OnSecond);
            _log.Write(LogLevel.Notice, LogEvent.Started, "started");
            _service.Ready();
            _signals.Run(Reload, ReopenLogs);
            _service.Stopping();
            _log.Write(LogLevel.Notice, LogEvent.Stopping, $"stopping, {_connections?.Count ?? 0} connections are open");
            return 0;
        }
        finally
        {
            _listeners.ForEach(l => l.Dispose());
            _connections?.CloseAllAsync(_config.Main.ShutdownTimeout!.Value).Wait();
            DeletePidFile();
            _log.Write(LogLevel.Notice, LogEvent.Stopped, "stopped");
        }
    }

    private bool StartHttp()
    {
        HttpConfig? http;
        try
        {
            http = _config.BuildHttp(OpenAccessLog, []);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return StartFailed($"cannot open an access log: {e.Message}");
        }

        if (http is null)
        {
            return true;
        }

        _connections = new ConnectionTable(_budget, _config.Main.Connections!.Value, http.ConnectionsPerClient);
        var services = new HttpServices(_buffers, _budget, _log);
        try
        {
            http.Activate(services);
        }
        catch (ResourceException e)
        {
            return StartFailed(e.Message);
        }

        var pipeline = new RequestPipeline(_log);
        foreach (HttpListenerSettings settings in http.Listeners)
        {
            var endpoint = new Http1Endpoint(settings, pipeline, services, _timers, Program.Version.Split('+')[0]);
            try
            {
                _listeners.Add(new Listener(settings.Address, settings.Backlog, _connections, endpoint.Create, this));
            }
            catch (SocketException e)
            {
                _log.Write(LogLevel.Emergency, LogEvent.ListenFailed, $"cannot listen on {settings.Address}: {e.Message}");
                return StartFailed($"cannot listen on {settings.Address}: {e.Message}");
            }
        }

        // Every address is open before the first connection is accepted, so a failed start serves nobody.
        foreach (Listener listener in _listeners)
        {
            listener.Start();
            _log.Write(LogLevel.Notice, LogEvent.Listening, $"listening on {listener.Address}");
        }

        return true;
    }

    private bool StartFailed(string message)
    {
        Console.Error.WriteLine($"netwebserver: [emerg] {message}");
        return false;
    }

    private AccessLog OpenAccessLog(AccessLogSpec spec)
    {
        // One channel for each real file, whatever names the configuration uses for it. Two writers
        // would rotate the file under each other.
        FileLogOutput output = OpenFile(spec.Path, _config);
        string identity = LogFiles.Identity(spec.Path);
        if (_channels.TryGetValue(identity, out LogChannel? channel))
        {
            output.Dispose();
            if (channel.Overflow != spec.Overflow)
            {
                throw new IOException($"\"{spec.Path}\" is already in use as \"{channel.Name}\" with a different \"overflow\" setting");
            }
        }
        else
        {
            int stripes = Math.Clamp(Environment.ProcessorCount / 4, 1, 4);
            channel = _logs.Open(output, spec.Overflow, stripes);
            _channels.Add(identity, channel);
        }

        return new AccessLog(spec.Format, channel, spec.Condition);
    }

    private void Reload() => _log.Write(
        LogLevel.Warning, LogEvent.None, "reload is not available in this version; the configuration was not changed");

    private void ReopenLogs()
    {
        _logs.Reopen();
        _log.Write(LogLevel.Notice, LogEvent.LogsReopened, "log files reopened");
    }

    /// <summary>Runs once per second on the timer thread.</summary>
    private void OnSecond()
    {
        _log.ReportSuppressed();
        long drops = _channels.Values.Sum(l => l.Dropped);
        if (drops > _reportedDrops)
        {
            _log.Write(LogLevel.Error, LogEvent.LogEntriesDropped, $"{drops - _reportedDrops} log entries were dropped because the log buffers were full; the disk may be too slow or full");
            _reportedDrops = drops;
        }

        MemoryPressure pressure = _budget.Pressure;
        if (pressure != MemoryPressure.Normal)
        {
            int closed = _connections?.CloseIdle(Math.Max(100, _connections.Count / 10)) ?? 0;
            _log.Write(LogLevel.Warning, LogEvent.ConnectionRefusedMemory, $"memory is short ({_budget.Used >> 20} MB used); closed {closed} waiting connections");
        }

        if (++_seconds % MaintenanceSeconds == 0 || pressure != MemoryPressure.Normal)
        {
            _buffers.Trim();
        }
    }

    private void CheckPlatform()
    {
        if (!SystemInfo.HasTls13)
        {
            _log.Write(LogLevel.Notice, LogEvent.PlatformLimit, "TLS 1.3 and HTTP/3 are not available on this version of Windows");
        }

        if (SystemInfo.RuntimeOverrides is { Count: > 0 } variables)
        {
            _log.Write(
                LogLevel.Warning,
                LogEvent.PlatformLimit,
                $"environment variables that change the .NET runtime or OpenSSL are set: {string.Join(", ", variables)}");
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
            return StartFailed($"cannot write the pid file \"{path}\": {e.Message}");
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
