using System.Net;
using System.Net.Sockets;
using NETWebServer.Configuration;
using NETWebServer.Core;
using NETWebServer.Http;
using NETWebServer.Http.Server;
using NETWebServer.Logging;
using NETWebServer.Net;
using NETWebServer.Platform;
using NETWebServer.StreamProxy;

namespace NETWebServer.Server;

/// <summary>
/// Starts the server, carries out commands one after another, and stops it. Everything here runs on
/// the main thread, except <see cref="OnSecond"/> and what the listeners report.
/// </summary>
internal sealed class ServerHost : IDisposable, IListenerEvents
{
    private const int MaintenanceSeconds = 10;
    private const int MaxRetired = 4;
    private const int ManyEnded = 1000;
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

    /// <summary>The chain that each certificate was first used with.</summary>
    private readonly Dictionary<string, string> _chains = [];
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
    private int _mostConnections;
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
        _running!.DisposeSettings();
        _retired.ForEach(r => r.DisposeSettings());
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

    /// <summary>Windows keeps the first chain of a certificate until the process ends. A renewed certificate is another one.</summary>
    private void CheckChains(IEnumerable<CertificateInUse> certificates)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        foreach (CertificateInUse certificate in certificates)
        {
            if (!_chains.TryAdd(certificate.Id, certificate.ChainId) && _chains[certificate.Id] != certificate.ChainId)
            {
                _log.Write(LogLevel.Warning, LogEvent.CertificateChainKept,
                    $"the intermediate certificates for \"{certificate.Subject}\" changed; Windows may send the earlier ones until the server is restarted");
            }
        }
    }

    /// <summary>
    /// Puts a configuration into use. First comes everything that can fail, without touching what
    /// runs now, and then the change itself, which cannot. Returns the reason if it failed.
    /// </summary>
    private string? Apply(ServerConfig config, ServerLogs.LogSet logs)
    {
        HttpConfig? http = null;
        StreamConfig? stream = null;
        List<Address> addresses;
        var added = new List<Front>();
        ControlServer? control = null;
        AuditLog? audit = null;
        string? pidFile = null;
        bool ready = false;
        try
        {
            http = config.BuildHttp(logs.OpenAccessLog);
            http?.Activate(_services);
            stream = config.BuildStream(logs.OpenAccessChannel);
            stream?.Activate(_services);
            addresses =
            [
                .. (http?.Listeners ?? []).Select(l => new Address(l.Address, l.IsQuic, l.Backlog, l)),
                .. (stream?.Listeners ?? []).Select(l => new Address(l.Address, IsQuic: false, l.Backlog, l)),
            ];
            foreach (Address address in addresses.Where(a => !_fronts.Exists(f => f.IsFor(a))))
            {
                added.Add(new Front(this, address, _fronts.Concat(added).Any(f => f.IsQuicOn(address.EndPoint.Port))));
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
                stream?.Dispose();
            }
        }

        foreach (ConfigProblem warning in config.Result.Warnings)
        {
            _log.Write(LogLevel.Warning, LogEvent.ConfigurationWarning, warning.ToString());
        }

        CheckChains([.. http?.Certificates ?? [], .. stream?.Certificates ?? []]);
        logs.Commit(_log);
        _budget.Limit = config.Main.MemoryBudget!.Value;
        _connections.SetLimits(
            config.Main.Connections!.Value,
            PerClient(http, stream),
            client => http?.IsTrustedProxy(client) == true || stream?.IsTrustedProxy(client) == true);
        CheckOpenFiles(config);
        ChangeFronts(addresses, added);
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

        _running = new Running(config, logs, http, stream);
        _metrics.Applied(http, stream);
        return null;
    }

    /// <summary>The larger limit of the two blocks, because the connections of a client are counted together. Zero means none.</summary>
    private static int PerClient(HttpConfig? http, StreamConfig? stream) =>
        http?.ConnectionsPerClient == 0 || stream?.ConnectionsPerClient == 0
            ? 0
            : Math.Max(http?.ConnectionsPerClient ?? 0, stream?.ConnectionsPerClient ?? 0);

    private void ChangeFronts(List<Address> addresses, List<Front> added)
    {
        foreach (Front front in _fronts.ToList())
        {
            if (addresses.Find(front.IsFor) is not { } address)
            {
                front.Listener.Dispose();
                front.Close();
                _fronts.Remove(front);
                _log.Write(LogLevel.Notice, LogEvent.ListeningEnded, $"no longer listening on {front}");
                continue;
            }

            front.Update(address.Settings);
            if (address.Backlog != front.Backlog)
            {
                _log.Write(LogLevel.Warning, LogEvent.ConfigurationWarning, $"the new \"backlog\" of {front} takes effect after a restart");
            }
        }

        _connections.SettingsChanged();
        foreach (Front front in added)
        {
            front.Listener.Start();
            _fronts.Add(front);
            _log.Write(LogLevel.Notice, LogEvent.Listening, $"listening on {front}");
        }
    }

    /// <summary>Frees old configurations once no request uses them any more.</summary>
    private void DropUnusedConfigurations()
    {
        // A long download may keep one for hours, so look less and less often.
        _retireDelay = _retireDelay * 2 < LastRetireDelay ? _retireDelay * 2 : LastRetireDelay;
        HashSet<object> used = _connections.CollectSettingsInUse();
        foreach (Running old in _retired.Where(r => !r.IsInUse(used)).ToList())
        {
            _retired.Remove(old);
            old.DisposeSettings();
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
            ReturnMemoryAfterMany();
        }
    }

    /// <summary>After many connections have ended, their native memory goes back to the system.</summary>
    private void ReturnMemoryAfterMany()
    {
        int count = _connections.Count;
        _mostConnections = Math.Max(_mostConnections, count);
        if (_mostConnections - count >= ManyEnded)
        {
            _mostConnections = count;

            // Not on the timer thread, because it can take a while.
            ThreadPool.QueueUserWorkItem(static _ => LowMemory.ReturnFree());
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

    /// <summary>An address in a configuration.</summary>
    /// <param name="EndPoint">As written in the configuration. The port may be 0.</param>
    /// <param name="IsQuic">Whether it is for HTTP/3 and not for TCP. Both can use the same number.</param>
    /// <param name="Backlog">The length of the queue.</param>
    /// <param name="Settings">For HTTP or for a TCP proxy.</param>
    private sealed record Address(IPEndPoint EndPoint, bool IsQuic, int Backlog, object Settings);

    /// <summary>One address that the server listens on. A reload can change what it is for.</summary>
    private sealed class Front
    {
        private readonly ServerHost _host;
        private readonly IPEndPoint _configured;
        private readonly bool _isQuic;
        private volatile object _endpoint;

        /// <param name="host">The server.</param>
        /// <param name="address">Where to listen.</param>
        /// <param name="isPortOurs">Whether another front uses the port for QUIC.</param>
        /// <exception cref="IOException">The address cannot be used.</exception>
        public Front(ServerHost host, Address address, bool isPortOurs)
        {
            _host = host;
            _endpoint = Create(address.Settings);
            _configured = address.EndPoint;
            _isQuic = address.IsQuic;
            Backlog = address.Backlog;
            try
            {
                Listener = address.IsQuic
                    ? ((Http1Endpoint)_endpoint).ListenForHttp3(host._connections, host, isPortOurs)
                    : new Listener(address.EndPoint, address.Backlog, host._connections, Accept, host);
            }
            catch (SocketException e)
            {
                throw new IOException($"cannot listen on {address.EndPoint}{(address.IsQuic ? " for HTTP/3" : "")}: {e.Message}", e);
            }
        }

        /// <summary>The length of the queue that it was opened with.</summary>
        public int Backlog { get; }

        public IServerListener Listener { get; }

        public bool IsFor(Address address) => address.IsQuic == _isQuic && address.EndPoint.Equals(_configured);

        public bool IsQuicOn(int port) => _isQuic && _configured.Port == port;

        public override string ToString() => _isQuic ? $"{Listener.Address} for HTTP/3" : Listener.Address.ToString();

        public void Update(object settings)
        {
            switch (_endpoint, settings)
            {
                case (Http1Endpoint http, HttpListenerSettings next):
                    http.Update(next);
                    break;
                case (StreamEndpoint stream, StreamListenerSettings next):
                    stream.Update(next);
                    break;
                default:
                    object old = _endpoint;
                    _endpoint = Create(settings);
                    (old as Http1Endpoint)?.Close();
                    break;
            }
        }

        /// <summary>Lets HTTP connections end after their current request. A TCP session goes on until it ends by itself.</summary>
        public void Close() => (_endpoint as Http1Endpoint)?.Close();

        private Connection Accept(Transport transport) =>
            _endpoint is Http1Endpoint http ? http.Create(transport) : ((StreamEndpoint)_endpoint).Create(transport);

        private object Create(object settings) => settings is HttpListenerSettings http
            ? new Http1Endpoint(http, _host._pipeline, _host._services, _host._timers, Program.Version.Split('+')[0])
            : new StreamEndpoint((StreamListenerSettings)settings, _host._services, _host._metrics.Sessions);
    }

    /// <summary>A configuration in use, and what is open only for it.</summary>
    private sealed record Running(ServerConfig Config, ServerLogs.LogSet Logs, HttpConfig? Http, StreamConfig? Stream)
    {
        /// <param name="used">Every settings object that a connection still needs.</param>
        public bool IsInUse(HashSet<object> used) =>
            Http?.IsInUse == true || (Http?.Listeners.Any(used.Contains) ?? false) || (Stream?.Listeners.Any(used.Contains) ?? false);

        public void DisposeSettings()
        {
            Http?.Dispose();
            Stream?.Dispose();
        }
    }
}
