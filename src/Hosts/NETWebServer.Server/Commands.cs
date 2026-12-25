using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace NETWebServer.Server;

internal enum ServerCommand
{
    Reload,

    /// <summary>Open the log files again.</summary>
    Reopen,

    /// <summary>Finish the requests in progress, then stop.</summary>
    Quit,

    /// <summary>Stop now.</summary>
    Stop,

    /// <summary>Delete responses from a cache.</summary>
    Purge,
}

/// <param name="Command">What to do.</param>
/// <param name="Source">Who asked, for the audit log.</param>
/// <param name="Done">Told the result: null if it worked, or else what went wrong.</param>
internal sealed record CommandRequest(ServerCommand Command, string Source, Action<string?>? Done = null)
{
    /// <summary>What to delete, for <see cref="ServerCommand.Purge"/>.</summary>
    public PurgeRequest? Purge { get; init; }

    /// <summary>Set once it was deleted on another thread, so that the main thread can report it.</summary>
    public Action? Report { get; init; }
}

/// <summary>
/// Collects what signals, the control socket and the service manager ask for, so that the main
/// thread does it one after another. Create it before anything else: a signal without a handler
/// ends the process, even while the configuration is still being read.
/// </summary>
internal sealed class Commands : IDisposable
{
    // SIGUSR1 has no name in .NET, but its number on Linux is accepted.
    private const int LinuxUser1 = 10;

    private readonly List<PosixSignalRegistration> _registrations = [];
    private readonly BlockingCollection<CommandRequest> _queue = [];

    public Commands()
    {
        On(PosixSignal.SIGINT, ServerCommand.Quit);
        On(PosixSignal.SIGTERM, ServerCommand.Quit);
        On(PosixSignal.SIGQUIT, ServerCommand.Quit);
        On(PosixSignal.SIGHUP, ServerCommand.Reload);
        if (OperatingSystem.IsLinux())
        {
            On((PosixSignal)LinuxUser1, ServerCommand.Reopen);
        }
    }

    public static bool TryParse(string text, out ServerCommand command)
    {
        ServerCommand? found = text switch
        {
            "reload" => ServerCommand.Reload,
            "reopen" => ServerCommand.Reopen,
            "quit" => ServerCommand.Quit,
            "stop" => ServerCommand.Stop,
            _ => null,
        };
        command = found ?? default;
        return found is not null;
    }

    public void Add(CommandRequest request) => _queue.Add(request);

    /// <summary>Waits for the next request. Returns null when the time is over.</summary>
    public CommandRequest? Take(TimeSpan patience) => _queue.TryTake(out CommandRequest? request, patience) ? request : null;

    public void Dispose()
    {
        _registrations.ForEach(r => r.Dispose());
        _queue.Dispose();
    }

    private void On(PosixSignal signal, ServerCommand command) => _registrations.Add(PosixSignalRegistration.Create(signal, context =>
    {
        // Cancelling the default action lets the main thread finish and flush the logs.
        context.Cancel = true;
        Add(new CommandRequest(command, "signal"));
    }));
}
