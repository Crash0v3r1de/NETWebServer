using NETWebServer.Configuration;
using NETWebServer.Logging;
using NETWebServer.Platform;

namespace NETWebServer.Server;

/// <summary>Settings outside every block, plus <c>events</c>.</summary>
internal sealed class MainSettings : IConfigSettings
{
    private const string Events = "events";

    public static IReadOnlyList<DirectiveSpec> Directives { get; } =
    [
        new("error_log", [ConfigBinder.Main], 1, 2, SetErrorLog),
        new("pid", [ConfigBinder.Main], 1, 1, c => c.Scope.Get<MainSettings>().PidFile = c.Document.ResolvePath(c.Arg(0))),
        new("memory_budget", [ConfigBinder.Main], 1, 1, c => c.Scope.Get<MainSettings>().MemoryBudget = c.Size(0, min: 16 << 20)),
        new(Events, [ConfigBinder.Main], 0, 0, _ => { }) { Opens = Events },

        // nginx has this in "events". It is also accepted outside, because there is only one process.
        new("worker_connections", [ConfigBinder.Main, Events], 1, 1, SetConnections),
    ];

    public string? ErrorLogPath { get; private set; }

    public bool LogToConsole { get; private set; }

    public LogLevel ErrorLogLevel { get; private set; } = LogLevel.Error;

    public string? PidFile { get; private set; }

    public long? MemoryBudget { get; private set; }

    public int? Connections { get; private set; }

    public void InheritFrom(IConfigSettings? outer)
    {
        if (outer is null)
        {
            Connections ??= 10_000;

            // Leave room for TLS and the runtime, whose memory the budget only estimates.
            MemoryBudget ??= Math.Max(SystemInfo.AvailableMemory / 2, 16 << 20);
        }
    }

    private static void SetErrorLog(DirectiveContext c)
    {
        MainSettings settings = c.Scope.Get<MainSettings>();
        if (c.Arg(0) == "stderr")
        {
            settings.LogToConsole = true;
        }
        else
        {
            settings.ErrorLogPath = c.Document.ResolvePath(c.Arg(0));
        }

        if (c.ArgCount == 2)
        {
            if (LogLevels.TryParse(c.Arg(1), out LogLevel level))
            {
                settings.ErrorLogLevel = level;
            }
            else
            {
                c.Error(1, $"unknown log level \"{c.Arg(1)}\"");
            }
        }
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
