using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using NETWebServer.Php.Contracts;
using NETWebServer.Platform;
using NETWebServer.Platform.Process;

namespace NETWebServer.PhpHost;

/// <summary>What workers are started with. A reload makes a new one.</summary>
internal sealed record WorkerPlan(PhpPool Pool, PhpProgram Php);

/// <summary>What a worker left behind.</summary>
internal enum SlotState
{
    /// <summary>Nothing can be seen.</summary>
    Unknown,

    /// <summary>It never served its last client, or nobody has come.</summary>
    Unused,

    /// <summary>It finished its last client.</summary>
    Finished,

    /// <summary>A client is waiting for the next worker already.</summary>
    Waiting,
}

/// <summary>A place for one worker after another, with what clients reach it through.</summary>
internal abstract class WorkerSlot : IDisposable
{
    /// <exception cref="System.ComponentModel.Win32Exception">The system refused to start it.</exception>
    /// <exception cref="IOException">Something that it needs cannot be written.</exception>
    public abstract ChildProcess Start(WorkerPlan plan, SafeHandle output);

    /// <summary>Asks the worker to end after the request in progress. It may take several calls.</summary>
    public abstract void AskToEnd(ChildProcess child);

    /// <summary>Makes the slot ready for the next worker.</summary>
    public virtual SlotState Recover(bool crashed) => SlotState.Unknown;

    /// <summary>Lets PHP take over new settings by itself. Returns false if the worker must be replaced.</summary>
    public virtual bool TryReload(WorkerPlan plan, ChildProcess child) => false;

    public virtual void Dispose()
    {
    }

    /// <summary>Starts <c>php-cgi</c> with a pipe or a socket as its standard input.</summary>
    protected static ChildProcess StartCgi(WorkerPlan plan, int index, SafeHandle input, SafeHandle? output, IReadOnlyList<SafeHandle> inherited, string? shutdownEvent)
    {
        const long Overhead = 128L << 20;
        const int MaxProcesses = 16;
        List<string> arguments = plan.Pool.Ini is { } ini ? ["-c", ini] : [];
        foreach ((string name, string value) in PhpProgram.Settings(plan.Pool))
        {
            // With quotation marks, because PHP reads this as a line of php.ini.
            arguments.AddRange(["-d", $"{name}=\"{value}\""]);
        }

        // Not all workers should end at the same moment.
        int requests = plan.Pool.MaxRequests;
        requests = Math.Max(1, requests - (int)((long)requests * index / (2L * plan.Pool.Workers)));
        Dictionary<string, string> environment = PhpProgram.EnvironmentOf(plan.Pool, plan.Php.Path);
        environment["PHP_FCGI_MAX_REQUESTS"] = requests.ToString(CultureInfo.InvariantCulture);
        if (shutdownEvent is not null)
        {
            environment["_FCGI_SHUTDOWN_EVENT_"] = shutdownEvent;
        }

        return ChildProcess.Start(new ChildStart(plan.Php.Path, arguments, environment, plan.Pool.Data, input, output)
        {
            Inherited = inherited,
            MemoryLimit = plan.Pool.MemoryLimit + Overhead,
            MaxProcesses = MaxProcesses,
        });
    }
}

/// <summary>Windows: each worker has a server end of the pipe to itself.</summary>
[SupportedOSPlatform("windows")]
internal sealed class PipeSlot(int index, WorkerPipe pipe) : WorkerSlot
{
    private EventWaitHandle? _end;

    /// <summary>Creates the slot. The first one takes the name of the pipe, and fails if it is in use.</summary>
    public static PipeSlot Create(PhpPool pool, int index, bool isFirst)
    {
        using var self = WindowsIdentity.GetCurrent();
        SecurityIdentifier client = pool.Mode == PhpMode.Development ? self.User! : ServiceAccount.SidOf(PhpPool.WebServerService);
        return new PipeSlot(index, WorkerPipe.Create(pool.Pipe, client, isFirst));
    }

    public override ChildProcess Start(WorkerPlan plan, SafeHandle output)
    {
        // PHP knows this event from the web server of Windows: it ends when the event is set.
        _end?.Dispose();
        _end = new EventWaitHandle(false, EventResetMode.ManualReset);
        SafeHandle handle = _end.SafeWaitHandle;

        // PHP speaks FastCGI only if it has no output, so its messages can be seen only in PhpProgram.
        return StartCgi(plan, index, pipe.Handle, null, [handle], handle.DangerousGetHandle().ToString(CultureInfo.InvariantCulture));
    }

    public override void AskToEnd(ChildProcess child) => _end?.Set();

    public override SlotState Recover(bool crashed)
    {
        PipeState state = pipe.State;
        if (!crashed && state == PipeState.Listening)
        {
            return SlotState.Unused;
        }

        // A client may have come between the last look of the worker and its end. The next worker serves it.
        if (!crashed && state == PipeState.Connected)
        {
            return SlotState.Waiting;
        }

        // Also needed if the client has gone already, because a new worker could not use the pipe.
        pipe.Reset();
        return SlotState.Finished;
    }

    public override void Dispose()
    {
        _end?.Dispose();
        pipe.Dispose();
    }
}

/// <summary>Linux without PHP-FPM: all workers accept connections from one socket, which this program keeps open.</summary>
[UnsupportedOSPlatform("windows")]
internal sealed class SocketSlot(int index, Socket listener) : WorkerSlot
{
    private const int FinishAndEnd = 10;
    private const long RepeatMs = 5000;

    private long _askAgainAt;

    public override ChildProcess Start(WorkerPlan plan, SafeHandle output)
    {
        _askAgainAt = 0;
        return StartCgi(plan, index, listener.SafeHandle, output, [], null);
    }

    public override void AskToEnd(ChildProcess child)
    {
        // A signal can come just before the worker starts to wait, and is then missed. It also ends
        // a "sleep" in a script early, so it is not repeated often.
        if (Environment.TickCount64 >= _askAgainAt)
        {
            _askAgainAt = Environment.TickCount64 + RepeatMs;
            child.Signal(FinishAndEnd);
        }
    }
}

/// <summary>Linux with PHP-FPM, which starts and replaces workers itself. The one child here is its main process.</summary>
[UnsupportedOSPlatform("windows")]
internal sealed class ManagerSlot : WorkerSlot
{
    private const int FinishAndEnd = 3;
    private const int Restart = 12;

    public override ChildProcess Start(WorkerPlan plan, SafeHandle output)
    {
        string file = Write(plan);
        string[] ini = plan.Pool.Ini is { } path ? ["-c", path] : [];
        using var nothing = File.OpenHandle("/dev/null");
        return ChildProcess.Start(new ChildStart(
            plan.Php.Path, ["--nodaemonize", "--fpm-config", file, .. ini], PhpProgram.EnvironmentOf(plan.Pool, plan.Php.Path), plan.Pool.Data, nothing, output));
    }

    public override void AskToEnd(ChildProcess child) => child.Signal(FinishAndEnd);

    public override bool TryReload(WorkerPlan plan, ChildProcess child)
    {
        Write(plan);
        child.Signal(Restart);
        return true;
    }

    /// <summary>The settings for PHP-FPM.</summary>
    internal static string Describe(PhpPool pool)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"""
            [global]
            daemonize = no
            error_log = /proc/self/fd/2
            log_level = warning
            log_limit = 8192
            process_control_timeout = 30s
            [{pool.Name}]
            listen = {pool.Socket}
            listen.mode = 0660
            listen.backlog = 511
            pm = static
            pm.max_children = {pool.Workers}
            pm.max_requests = {pool.MaxRequests}
            clear_env = yes
            catch_workers_output = yes
            decorate_workers_output = no
            security.limit_extensions = .php

            """);
        foreach ((string name, string value) in PhpProgram.EnvironmentOf(pool, ""))
        {
            text.Append(CultureInfo.InvariantCulture, $"env[{name}] = \"{value}\"\n");
        }

        foreach ((string name, string value) in PhpProgram.Settings(pool))
        {
            // Scripts may change the settings that the configuration of the pool chose, as they may with php.ini.
            string kind = pool.Values.Any(v => v.Key == name) ? "php_value" : "php_admin_value";
            text.Append(CultureInfo.InvariantCulture, $"{kind}[{name}] = \"{value}\"\n");
        }

        return text.ToString();
    }

    /// <summary>Writes them each time they are needed, so changes by a script do not last.</summary>
    private static string Write(WorkerPlan plan)
    {
        string file = Path.Combine(plan.Pool.SocketFolder, "php-fpm.conf");
        Directory.CreateDirectory(plan.Pool.SocketFolder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(file, Describe(plan.Pool));
        return file;
    }
}
