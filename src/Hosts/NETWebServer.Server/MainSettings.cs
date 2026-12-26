using NETWebServer.Configuration;
using NETWebServer.Logging;
using NETWebServer.Platform;

namespace NETWebServer.Server;

/// <summary>Settings outside every block, plus <c>events</c>.</summary>
internal sealed class MainSettings : IConfigSettings
{
    private const string Events = "events";
    private const string Off = "off";

    public static IReadOnlyList<DirectiveSpec> Directives { get; } =
    [
        new("error_log", [ConfigBinder.Main], 1, 2, AddErrorLog) { Repeatable = true },
        new("pid", [ConfigBinder.Main], 1, 1, c => c.Scope.Get<MainSettings>().PidFile = c.Document.ResolvePath(c.Arg(0))),
        new("control_socket", [ConfigBinder.Main], 1, 1, SetControlSocket),
        new("audit_log", [ConfigBinder.Main], 1, 1, c => c.Scope.Get<MainSettings>().AuditLogPath = c.Arg(0) == Off ? "" : c.Document.ResolvePath(c.Arg(0))),
        new("memory_budget", [ConfigBinder.Main], 1, 1, c => c.Scope.Get<MainSettings>().MemoryBudget = c.Size(0, min: 16 << 20)),
        new("log_rotate", [ConfigBinder.Main], 1, 4, SetLogRotation),
        new("worker_shutdown_timeout", [ConfigBinder.Main], 1, 1, c => c.Scope.Get<MainSettings>().ShutdownTimeout = c.Time(0)),
        new(Events, [ConfigBinder.Main], 0, 0, _ => { }) { Opens = Events },

        // nginx has this in "events". It is also accepted outside, because there is only one process.
        new("worker_connections", [ConfigBinder.Main, Events], 1, 1, SetConnections),

        // Not ignored: the administrator would believe that the server gave up its rights.
        new("user", [ConfigBinder.Main], 1, 2, c => c.Error("\"user\" is not supported: the server never changes its account; choose the account of the service instead, as the install script does")),

        // One process with many threads needs none of these.
        DirectiveSpec.NotNeeded("worker_processes", [ConfigBinder.Main]),
        DirectiveSpec.NotNeeded("worker_cpu_affinity", [ConfigBinder.Main]),
        DirectiveSpec.NotNeeded("pcre_jit", [ConfigBinder.Main], flag: true),
        DirectiveSpec.NotNeeded("use", [Events]),
        DirectiveSpec.NotNeeded("multi_accept", [Events], flag: true),
        DirectiveSpec.NotNeeded("accept_mutex", [Events], flag: true),
    ];

    /// <summary>The name of standard error where a file is expected.</summary>
    public const string Console = "stderr";

    /// <summary>Paths, addresses for syslog, or <see cref="Console"/>. Empty for the default.</summary>
    public List<(string Target, LogLevel Level)> ErrorLogs { get; } = [];

    public string? PidFile { get; private set; }

    /// <summary>The local socket for commands such as <c>netwebserver -s reload</c>. Empty means none, null the default.</summary>
    public string? ControlSocket { get; private set; }

    /// <summary>Where reloads and commands are recorded. Empty means nowhere, null the default.</summary>
    public string? AuditLogPath { get; private set; }

    public long? MemoryBudget { get; private set; }

    /// <summary>Applies to every log file. Null leaves rotation to other tools.</summary>
    public LogRotation? LogRotation { get; private set; }

    /// <summary>How long requests in progress may take to finish when the server stops.</summary>
    public TimeSpan? ShutdownTimeout { get; private set; }

    public int? Connections { get; private set; }

    public void InheritFrom(IConfigSettings? outer)
    {
        if (outer is null)
        {
            Connections ??= 10_000;
            ShutdownTimeout ??= TimeSpan.FromSeconds(30);

            // Leave room for TLS and the runtime, whose memory the budget only estimates.
            MemoryBudget ??= Math.Max(SystemInfo.AvailableMemory / 2, 16 << 20);
        }
    }

    /// <summary>Finds the socket without checking anything else, so that a server with a broken new configuration can still be told to stop.</summary>
    public static string FindControlSocket(ConfigDocument document)
    {
        ConfigDirective? directive = document.Expand(document.Main.Directives).FirstOrDefault(d => d.Name == "control_socket" && d.Args.Count == 1);
        return directive is null ? DefaultControlSocket(document)
            : directive.Arg(0) == Off ? "" : document.ResolvePath(directive.Arg(0));
    }

    public static string DefaultControlSocket(ConfigDocument document) => document.ResolvePath(Path.Combine("run", "control.sock"));

    private static void SetControlSocket(DirectiveContext c)
    {
        string path = c.Arg(0) == Off ? "" : c.Document.ResolvePath(c.Arg(0));
        if (System.Text.Encoding.UTF8.GetByteCount(path) > LocalSocket.MaxPathBytes)
        {
            c.Error(0, $"the path \"{path}\" is longer than {LocalSocket.MaxPathBytes} bytes, which is the limit for sockets");
        }

        c.Scope.Get<MainSettings>().ControlSocket = path;
    }

    private static void AddErrorLog(DirectiveContext c)
    {
        LogLevel level = LogLevel.Error;
        if (c.ArgCount == 2 && !LogLevels.TryParse(c.Arg(1), out level))
        {
            c.Error(1, $"unknown log level \"{c.Arg(1)}\"");
        }

        string target = c.Arg(0);
        if (SyslogAddress.IsOne(target))
        {
            if (SyslogAddress.Parse(target, out string? problem) is null)
            {
                c.Error(0, problem!);
            }
        }
        else if (target != Console)
        {
            target = c.Document.ResolvePath(target);
        }

        List<(string Target, LogLevel Level)> logs = c.Scope.Get<MainSettings>().ErrorLogs;
        if (logs.Exists(l => LogFiles.Comparer.Equals(l.Target, target)))
        {
            c.Error(0, $"\"{c.Arg(0)}\" is there twice");
        }

        logs.Add((target, level));
    }

    private static void SetLogRotation(DirectiveContext c)
    {
        var rotation = new LogRotation(0, false, 10, false);
        for (int i = 0; i < c.ArgCount; i++)
        {
            string option = c.Arg(i);
            if (option == "daily")
            {
                rotation = rotation with { Daily = true };
            }
            else if (option == "gzip")
            {
                rotation = rotation with { Compress = true };
            }
            else if (option.StartsWith("size=", StringComparison.Ordinal) && ConfigValue.TryParseSize(option[5..], out long size) && size >= 64 * 1024)
            {
                rotation = rotation with { MaxBytes = size };
            }
            else if (option.StartsWith("keep=", StringComparison.Ordinal) && ConfigValue.TryParseDigits(option.AsSpan(5), out long keep) && keep <= 1000)
            {
                rotation = rotation with { Keep = (int)keep };
            }
            else
            {
                c.Error(i, $"invalid \"log_rotate\" parameter \"{option}\"");
                return;
            }
        }

        if (rotation is { MaxBytes: 0, Daily: false })
        {
            c.Error("\"log_rotate\" needs \"size=\" (at least 64k) or \"daily\"");
            return;
        }

        c.Scope.Get<MainSettings>().LogRotation = rotation;
    }

    private static void SetConnections(DirectiveContext c)
    {
        ConfigScope main = c.Scope.Context == Events ? c.Scope.Outer! : c.Scope;
        MainSettings settings = main.Get<MainSettings>();
        if (settings.Connections is not null)
        {
            c.Error("\"worker_connections\" is set both inside and outside \"events\"");
            return;
        }

        settings.Connections = (int)c.Number(0, min: 1, max: 10_000_000);
    }
}
