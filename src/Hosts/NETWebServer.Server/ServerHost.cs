using System.Net;
using System.Net.Sockets;
using NETWebServer.Configuration;
using NETWebServer.Core;
using NETWebServer.Http;
using NETWebServer.Http.Server;
using NETWebServer.Logging;
using NETWebServer.Net;
using NETWebServer.Platform;

namespace NETWebServer.Server;

/// <summary>
/// Starts the server, carries out commands one after another, and stops it. Everything here runs on
/// the main thread, except <see cref="OnSecond"/> and what the listeners report.
/// </summary>
internal sealed class ServerHost : IDisposable, IListenerEvents
{
    private const int MaintenanceSeconds = 10;
    private const int MaxRetired = 4;
    private static readonly TimeSpan FirstRetireDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LastRetireDelay = TimeSpan.FromSeconds(30);

    private readonly CommandLine _options;
    private readonly Commands _commands;
    private readonly MemoryBudget _budget;
    private readonly LogPump _pump;
    private readonly ServerLogs _logs;
    private readonly ErrorLog _log;
    private readonly TimerWheel _timers;
    private readonly HttpServices _services;
    private readonly RequestPipeline _pipeline;
    private readonly ConnectionTable _connections;
    private readonly ProcessMetrics _metrics;
    private readonly ServiceNotifier _service;
    private readonly List<Front> _fronts = [];

    // Configurations that were replaced while some requests still used them.
    private readonly List<Running> _retired = [];
    private TimeSpan _retireDelay;
    private Running? _running;
    private ControlServer? _control;
    private AuditLog? _audit;
    private string? _pidFile;
    private int _seconds;
    private long _reportedDrops;

    private ServerHost(CommandLine options, ServerConfig config, Commands commands, ServiceNotifier service)
    {
        _service = service;
        _options = options;
        _commands = commands;
        _budget = new MemoryBudget(config.Main.MemoryBudget!.Value);
        _pump = new LogPump(_budget);
        _logs = new ServerLogs(_pump);
        _log = new ErrorLog(null, config.ErrorLogs.Max(l => l.Level), fallback: Console.Error.Write);
        _pump.OnWriteFailed = (failed, e) =>
        {
            // The failing log cannot report its own failure.
            if (_running is null || _running.Logs.ErrorChannels.Any(c => c.Channel != failed))
            {
                _log.Write(LogLevel.Error, LogEvent.LogWriteFailed, $"problem with \"{failed.Name}\"", e);
            }
            else
            {
                Console.Error.WriteLine($"netwebserver: problem with \"{failed.Name}\": {e.Message}");
            }
        };
        _timers = new TimerWheel(onError: e => _log.Write(LogLevel.Critical, LogEvent.UnhandledError, "a timer failed", e));
        _services = new HttpServices(new BufferPool(_budget), _budget, _log, _timers);
        _pipeline = new RequestPipeline(_log);
        _connections = new ConnectionTable(_budget, config.Main.Connections!.Value, maxPerClient: 0);
        _metrics = new ProcessMetrics(_connections, _services, _logs);
        _services.Metrics.AddSource(_metrics.Write);
    }

    public static int Run(CommandLine options, ServerConfig config, Commands commands, ServiceNotifier service)
    {
        using var host = new ServerHost(options, config, commands, service);
        return host.Run(config);
    }

    public void Dispose()
    {
        _timers.Dispose();
        _pump.Dispose();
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

    private int Run(ServerConfig config)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            _log.Write(LogLevel.Emergency, LogEvent.UnhandledError, $"unhandled error, the server is stopping: {e.ExceptionObject}");
            _pump.Dispose();
        };

        ServerLogs.LogSet logs;
        try
        {
            logs = _logs.Open(config);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"netwebserver: [emerg] cannot open the error log: {e.Message}");
            return 1;
        }

        // Before anything else, so that a failed start is in the log too.
        logs.Commit(_log);
        _log.Write(LogLevel.Notice, LogEvent.Starting, $"NETWebServer {Program.Version} starting on {SystemInfo.Description}");
        CheckPlatform();
        if (Apply(config, logs) is { } problem)
        {
            _log.Write(LogLevel.Emergency, LogEvent.StartFailed, problem);
            Console.Error.WriteLine($"netwebserver: [emerg] {problem}");
            logs.Dispose();
            return 1;
        }

        _timers.EverySecond(OnSecond);
        _log.Write(LogLevel.Notice, LogEvent.Started, "started");
        Audit("start", null, $"process {Environment.ProcessId}, user {Environment.UserName}", $"version {Program.Version}, {Describe(config)}");
        _service.Ready();

        bool fast = RunCommands();
        TimeSpan grace = fast ? TimeSpan.Zero : _running!.Config.Main.ShutdownTimeout!.Value;
        _service.Stopping(grace + TimeSpan.FromSeconds(10));
        Stop(grace);
        return 0;
    }

    /// <summary>Carries out commands until one ends the server. Returns whether it must stop without waiting.</summary>
    private bool RunCommands()
    {
        while (true)
        {
            CommandRequest? request = _commands.Take(_retired.Count == 0 ? Timeout.InfiniteTimeSpan : _retireDelay);
            switch (request?.Command)
            {
                case null:
                    DropUnusedConfigurations();
                    break;

                case ServerCommand.Reload:
                    string? problem = Reload(request.Source);
                    request.Done?.Invoke(problem);
                    if (_retired.Count > MaxRetired)
                    {
                        // With one reload after another, the wait above never runs out.
                        DropUnusedConfigurations();
                    }

                    break;

                case ServerCommand.Reopen:
                    ReopenLogs(request.Source);
                    request.Done?.Invoke(null);
                    break;

                case ServerCommand.Purge when request.Report is null:
                    _ = Task.Run(() => Purge(request));
                    break;

                case ServerCommand.Purge:
                    request.Report();
                    break;

                case ServerCommand.Quit or ServerCommand.Stop:
                    Audit(NameOf(request.Command), null, request.Source, "");
                    request.Done?.Invoke(null);
                    return request.Command == ServerCommand.Stop;
            }
        }
    }

    private void Stop(TimeSpan grace)
    {
        _log.Write(LogLevel.Notice, LogEvent.Stopping, $"stopping, {_connections.Count} connections are open");
        _fronts.ForEach(f => f.Listener.Dispose());
        Task closing = _connections.CloseAllAsync(grace);
        while (!closing.Wait(TimeSpan.FromMilliseconds(20)))
        {
            // The administrator may lose patience.
            if (_commands.Take(TimeSpan.Zero) is { } request)
            {
                if (request.Command == ServerCommand.Stop)
                {
                    Audit(NameOf(request.Command), null, request.Source, "");
                    _connections.CloseAllAsync(TimeSpan.Zero).Wait();
                }

                request.Done?.Invoke(request.Command is ServerCommand.Stop or ServerCommand.Quit ? null : "the server is stopping");
            }
        }

        _control?.Dispose();
        DeletePidFile(_pidFile);
        _log.Write(LogLevel.Notice, LogEvent.Stopped, "stopped");
        _audit?.Dispose();
        _running!.Http?.Dispose();
        _retired.ForEach(r => r.Http?.Dispose());
    }

    /// <summary>Loads the configuration again. If anything is wrong the old one stays, and the reasons are returned.</summary>
    private string? Reload(string source)
    {
        _log.Write(LogLevel.Notice, LogEvent.Reloading, $"reloading the configuration, requested by {source}");
        string? problem;
        ServerConfig? config = null;
        ServerLogs.LogSet? logs = null;
        try
        {
            config = ServerConfig.Load(_options.ConfigPath, _options.Prefix, out IReadOnlyList<ConfigProblem> problems);
            problem = config is null ? string.Join('\n', problems) : Apply(config, logs = _logs.Open(config));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            problem = $"cannot open the error log: {e.Message}";
        }
        catch (Exception e)
        {
            // An error in the server. It must not cost the configuration that works.
            problem = $"unexpected error: {e.Message}";
            _log.Write(LogLevel.Critical, LogEvent.UnhandledError, "the reload failed because of an error in the server", e);
        }

        if (problem is not null)
        {
            logs?.Dispose();
            foreach (string line in problem.Split('\n'))
            {
                _log.Write(LogLevel.Error, LogEvent.ConfigurationInvalid, line);
            }

            _log.Write(LogLevel.Error, LogEvent.ReloadFailed, "the configuration was not changed");
        }
        else
        {
            _log.Write(LogLevel.Notice, LogEvent.Reloaded, "the new configuration is in use");
        }

        _metrics.Reloaded(problem is null);
        Audit("reload", problem, source, config is null ? "" : Describe(config));
        return problem;
    }

    /// <summary>
    /// Puts a configuration into use. First comes everything that can fail, without touching what
    /// runs now, and then the change itself, which cannot. Returns the reason if it failed.
    /// </summary>
    private string? Apply(ServerConfig config, ServerLogs.LogSet logs)
    {
        HttpConfig? http = null;
        var added = new List<Front>();
        ControlServer? control = null;
        AuditLog? audit = null;
        string? pidFile = null;
        bool ready = false;
        try
        {
            http = config.BuildHttp(logs.OpenAccessLog);
            http?.Activate(_services);
            foreach (HttpListenerSettings settings in (http?.Listeners ?? []).Where(l => FindFront(l.Address) is null))
            {
                added.Add(OpenFront(settings));
            }

            if (config.ControlSocket.Length > 0 && config.ControlSocket != _control?.Path)
            {
                control = new ControlServer(config.ControlSocket, _commands, _log);
            }

            if (config.AuditLogPath.Length > 0 && config.AuditLogPath != _audit?.Path)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(config.AuditLogPath)!);
                audit = new AuditLog(config.AuditLogPath);
            }

            if (config.Main.PidFile is { } path && path != _pidFile)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, $"{Environment.ProcessId}\n");
                pidFile = path;
            }

            ready = true;
        }
        catch (Exception e) when (e is ConfigException or ResourceException or IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }
        finally
        {
            if (!ready)
            {
                added.ForEach(f => f.Listener.Dispose());
                control?.Dispose();
                audit?.Dispose();
                http?.Dispose();
            }
        }

        foreach (ConfigProblem warning in config.Result.Warnings)
        {
            _log.Write(LogLevel.Warning, LogEvent.ConfigurationWarning, warning.ToString());
        }

        logs.Commit(_log);
        _budget.Limit = config.Main.MemoryBudget!.Value;
        _connections.SetLimits(config.Main.Connections!.Value, http?.ConnectionsPerClient ?? 0, http is null ? null : http.IsTrustedProxy);
        CheckOpenFiles(config);
        ChangeFronts(http?.Listeners ?? [], added);
        if (control is not null || config.ControlSocket.Length == 0)
        {
            _control?.Dispose();
            _control = control;
        }

        if (audit is not null || config.AuditLogPath.Length == 0)
        {
            Audit("audit-end", null, "configuration", audit is null ? "the audit log was turned off" : $"continued in {audit.Path}");
            _audit?.Dispose();
            _audit = audit;
        }

        if (config.Main.PidFile != _pidFile)
        {
            DeletePidFile(_pidFile);
            _pidFile = pidFile;
        }

        if (_running is not null)
        {
            _retired.Add(_running);
            _retireDelay = FirstRetireDelay;
        }

        _running = new Running(config, logs, http);
        _metrics.Applied(http);
        return null;
    }

    private Front? FindFront(IPEndPoint address) => _fronts.Find(f => f.Configured.Equals(address));

    private Front OpenFront(HttpListenerSettings settings)
    {
        var endpoint = new Http1Endpoint(settings, _pipeline, _services, _timers, Program.Version.Split('+')[0]);
        try
        {
            return new Front(settings.Address, settings.Backlog, new Listener(settings.Address, settings.Backlog, _connections, endpoint.Create, this), endpoint);
        }
        catch (SocketException e)
        {
            throw new IOException($"cannot listen on {settings.Address}: {e.Message}", e);
        }
    }

    private void ChangeFronts(IReadOnlyList<HttpListenerSettings> listeners, List<Front> added)
    {
        foreach (Front front in _fronts.ToList())
        {
            if (listeners.FirstOrDefault(l => l.Address.Equals(front.Configured)) is not { } settings)
            {
                front.Listener.Dispose();
                front.Endpoint.Close();
                _fronts.Remove(front);
                _log.Write(LogLevel.Notice, LogEvent.ListeningEnded, $"no longer listening on {front.Listener.Address}");
                continue;
            }

            front.Endpoint.Update(settings);
            if (settings.Backlog != front.Backlog)
            {
                _log.Write(LogLevel.Warning, LogEvent.ConfigurationWarning, $"the new \"backlog\" of {front.Configured} takes effect after a restart");
            }
        }

        _connections.SettingsChanged();
        foreach (Front front in added)
        {
            front.Listener.Start();
            _fronts.Add(front);
            _log.Write(LogLevel.Notice, LogEvent.Listening, $"listening on {front.Listener.Address}");
        }
    }

    /// <summary>Frees old configurations once no request uses them any more.</summary>
    private void DropUnusedConfigurations()
    {
        // A long download may keep one for hours, so look less and less often.
        _retireDelay = _retireDelay * 2 < LastRetireDelay ? _retireDelay * 2 : LastRetireDelay;
        HashSet<object> used = _connections.CollectSettingsInUse();
        foreach (Running old in _retired.Where(r => r.Http is null || (!r.Http.IsInUse && !r.Http.Listeners.Any(used.Contains))).ToList())
        {
            _retired.Remove(old);
            old.Http?.Dispose();
            old.Logs.Dispose();
        }
    }

    /// <summary>Runs on another thread, because it can take long. The main thread reports the result.</summary>
    private void Purge(CommandRequest request)
    {
        PurgeRequest purge = request.Purge!;
        string? problem = null;
        long? count = null;
        try
        {
            count = purge.Run(_services.Shared);
            problem = count is null ? $"no location uses a cache \"{purge.Zone}\"" : null;
        }
        catch (Exception e)
        {
            problem = $"unexpected error: {e.Message}";
            _log.Write(LogLevel.Critical, LogEvent.UnhandledError, "a purge failed because of an error in the server", e);
        }

        try
        {
            _commands.Add(request with { Report = Report });
        }
        catch (Exception e) when (e is ObjectDisposedException or InvalidOperationException)
        {
            // The server has stopped in the meantime.
        }

        void Report()
        {
            if (count is not null)
            {
                _log.Write(LogLevel.Notice, LogEvent.CachePurged, $"deleted {count} responses: {purge}, requested by {request.Source}");
            }

            Audit("purge", problem, request.Source, purge.ToString());
            request.Done?.Invoke(problem);
        }
    }

    private void ReopenLogs(string source)
    {
        _pump.Reopen();
        try
        {
            _audit?.Reopen();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Write(LogLevel.Error, LogEvent.AuditFailed, "cannot open the audit log again; the old file stays in use", e);
        }

        _log.Write(LogLevel.Notice, LogEvent.LogsReopened, "log files reopened");
        Audit("reopen", null, source, "");
    }

    private void Audit(string action, string? problem, string source, string detail)
    {
        try
        {
            _audit?.Write(action, problem is null, source, problem is null ? detail : $"{problem}{(detail.Length > 0 ? "; " + detail : "")}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Refusing the command would also refuse the one that repairs the problem.
            _log.Write(LogLevel.Critical, LogEvent.AuditFailed, $"\"{action}\" by {source} could not be written to the audit log", e);
        }
    }

    private static string Describe(ServerConfig config) => $"configuration {config.Fingerprint}";

    private static string NameOf(ServerCommand command) => command.ToString().ToLowerInvariant();

    /// <summary>Runs once per second on the timer thread.</summary>
    private void OnSecond()
    {
        _log.ReportSuppressed();
        long drops = _logs.Dropped;
        if (drops > _reportedDrops)
        {
            _log.Write(LogLevel.Error, LogEvent.LogEntriesDropped, $"{drops - _reportedDrops} log entries were dropped because the log buffers were full; the disk may be too slow or full, or a syslog server does not answer");
            _reportedDrops = drops;
        }

        MemoryPressure pressure = _budget.Pressure;
        if (pressure != MemoryPressure.Normal)
        {
            int closed = _connections.CloseIdle(Math.Max(100, _connections.Count / 10));
            _log.Write(LogLevel.Warning, LogEvent.ConnectionRefusedMemory, $"memory is short ({_budget.Used >> 20} MB used); closed {closed} waiting connections");
        }

        if (++_seconds % MaintenanceSeconds == 0 || pressure != MemoryPressure.Normal)
        {
            _services.Buffers.Trim();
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
    }

    private void CheckOpenFiles(ServerConfig config)
    {
        // Each connection needs a file descriptor, and proxying will need a second one.
        if (SystemInfo.OpenFileLimit is { } limit && limit < config.Main.Connections!.Value + 64L)
        {
            _log.Write(
                LogLevel.Warning,
                LogEvent.PlatformLimit,
                $"worker_connections is {config.Main.Connections} but the system allows only {limit} open files; raise LimitNOFILE or ulimit -n");
        }
    }

    private void DeletePidFile(string? path)
    {
        if (path is null)
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Write(LogLevel.Warning, LogEvent.None, $"cannot delete the pid file \"{path}\"", e);
        }
    }

    /// <summary>One address that the server listens on.</summary>
    /// <param name="Configured">As written in the configuration. The port may be 0.</param>
    /// <param name="Backlog">The queue length it was opened with.</param>
    /// <param name="Listener">Accepts the connections.</param>
    /// <param name="Endpoint">Serves them.</param>
    private sealed record Front(IPEndPoint Configured, int Backlog, Listener Listener, Http1Endpoint Endpoint);

    /// <summary>A configuration in use, and what is open only for it.</summary>
    private sealed record Running(ServerConfig Config, ServerLogs.LogSet Logs, HttpConfig? Http);
}
