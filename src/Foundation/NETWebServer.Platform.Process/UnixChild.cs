using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;

namespace NETWebServer.Platform.Process;

/// <summary>A child on Linux, started with <c>posix_spawn</c>.</summary>
internal sealed partial class UnixChild : ChildProcess
{
    private const short SetProcessGroup = 0x02;
    private const short SetDefaultSignals = 0x04;
    private const short SetSignalMask = 0x08;
    private const int SigKill = 9;
    private const int Interrupted = 4;
    private const int WaiterStackBytes = 128 * 1024;

    // The C library's structures are opaque. These sizes are larger than those of any library.
    private const int ActionsBytes = 512;
    private const int AttributesBytes = 1024;
    private const int SignalSetBytes = 256;

    private readonly Lock _lock = new();
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _isReaped;

    public UnixChild(ChildStart start)
    {
        Id = Spawn(start);

        // Blocking in waitpid is the one way that works with every kernel and cannot take the
        // children of anybody else. There are few children, and the threads need little memory.
        new Thread(Wait, WaiterStackBytes) { IsBackground = true, Name = "nws-child" }.Start();
    }

    public override Task<int> Exited => _exited.Task;

    public override long Memory
    {
        get
        {
            // PHP-FPM is one child here and has the workers as its own children.
            string children = Read($"/proc/{Id}/task/{Id}/children");
            return children.Split(' ', StringSplitOptions.RemoveEmptyEntries).Append(Id.ToString(CultureInfo.InvariantCulture)).Sum(MemoryOf);
        }
    }

    public override void Signal(int signal) => Send(Id, signal);

    public override void Kill() => Send(-Id, SigKill);

    protected override void Dispose(bool disposing) => Kill();

    private static long MemoryOf(string id)
    {
        // Fields: total, resident, shared. Shared memory would be counted once for each worker.
        string[] fields = Read($"/proc/{id}/statm").Split(' ');
        return fields.Length > 2 && long.TryParse(fields[1], CultureInfo.InvariantCulture, out long resident) && long.TryParse(fields[2], CultureInfo.InvariantCulture, out long shared)
            ? (resident - shared) * Environment.SystemPageSize
            : 0;
    }

    private static string Read(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The process has ended.
            return "";
        }
    }

    /// <param name="target">The process, or the negative number of its group.</param>
    /// <param name="signal">What to send.</param>
    private void Send(int target, int signal)
    {
        lock (_lock)
        {
            // After the child was reaped its number may belong to another process. A group keeps its
            // number as long as it has a member, and Wait kills those that are left.
            if (!_isReaped)
            {
                _ = SendSignal(target, signal);
            }
        }
    }

    private void Wait()
    {
        // WNOWAIT leaves the child as a zombie, so that its group can still be killed safely.
        const int ProcessId = 1;
        const int ExitedOnly = 0x4;
        const int KeepZombie = 0x01000000;
        int status = 0;
        Span<byte> information = stackalloc byte[128];
        while (WaitId(ProcessId, Id, ref information[0], ExitedOnly | KeepZombie) == -1 && Marshal.GetLastPInvokeError() == Interrupted)
        {
            // A signal for this process came in between.
        }

        lock (_lock)
        {
            _ = SendSignal(-Id, SigKill);
            while (WaitPid(Id, ref status, 0) == -1 && Marshal.GetLastPInvokeError() == Interrupted)
            {
                // As above.
            }

            _isReaped = true;
        }

        int signal = status & 0x7F;
        _exited.SetResult(signal == 0 ? (status >> 8) & 0xFF : 128 + signal);
    }

    private static unsafe int Spawn(ChildStart start)
    {
        byte* actions = stackalloc byte[ActionsBytes];
        byte* attributes = stackalloc byte[AttributesBytes];
        byte* signals = stackalloc byte[SignalSetBytes];
        nint[] arguments = ToNative([start.Program, .. start.Arguments]);
        nint[] environment = ToNative(start.Environment.Select(e => $"{e.Key}={e.Value}"));
        bool inputHeld = false;
        bool outputHeld = false;
        Check(ActionsInit(actions));
        Check(AttributesInit(attributes));
        try
        {
            start.Input.DangerousAddRef(ref inputHeld);
            Check(ActionsAddDup2(actions, (int)start.Input.DangerousGetHandle(), 0));
            if (start.Output is { } output)
            {
                output.DangerousAddRef(ref outputHeld);
                Check(ActionsAddDup2(actions, (int)output.DangerousGetHandle(), 1));
                Check(ActionsAddDup2(actions, (int)output.DangerousGetHandle(), 2));
            }

            Check(ActionsAddChdir(actions, start.Folder));

            // .NET ignores some signals, and a child would go on ignoring them.
            _ = FillSignals(signals);
            Check(AttributesSetDefault(attributes, signals));
            _ = EmptySignals(signals);
            Check(AttributesSetMask(attributes, signals));
            Check(AttributesSetGroup(attributes, 0));
            Check(AttributesSetFlags(attributes, SetProcessGroup | SetDefaultSignals | SetSignalMask));

            // Every other handle of this process was opened by .NET, which marks them all as "close on exec".
            Check(PosixSpawn(out int id, start.Program, actions, attributes, arguments, environment));
            return id;
        }
        finally
        {
            _ = ActionsDestroy(actions);
            _ = AttributesDestroy(attributes);
            Free(arguments);
            Free(environment);
            if (inputHeld)
            {
                start.Input.DangerousRelease();
            }

            if (outputHeld)
            {
                start.Output!.DangerousRelease();
            }
        }
    }

    private static void Check(int error)
    {
        if (error != 0)
        {
            throw new Win32Exception(error);
        }
    }

    private static nint[] ToNative(IEnumerable<string> texts) => [.. texts.Select(Marshal.StringToCoTaskMemUTF8), 0];

    private static void Free(nint[] texts) => Array.ForEach(texts, Marshal.FreeCoTaskMem);

    [LibraryImport("libc", EntryPoint = "posix_spawn", StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int PosixSpawn(out int id, string program, byte* actions, byte* attributes, nint[] arguments, nint[] environment);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_init")]
    private static unsafe partial int ActionsInit(byte* actions);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_destroy")]
    private static unsafe partial int ActionsDestroy(byte* actions);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_adddup2")]
    private static unsafe partial int ActionsAddDup2(byte* actions, int from, int to);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_addchdir_np", StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int ActionsAddChdir(byte* actions, string folder);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_init")]
    private static unsafe partial int AttributesInit(byte* attributes);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_destroy")]
    private static unsafe partial int AttributesDestroy(byte* attributes);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_setflags")]
    private static unsafe partial int AttributesSetFlags(byte* attributes, short flags);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_setpgroup")]
    private static unsafe partial int AttributesSetGroup(byte* attributes, int group);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_setsigdefault")]
    private static unsafe partial int AttributesSetDefault(byte* attributes, byte* signals);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_setsigmask")]
    private static unsafe partial int AttributesSetMask(byte* attributes, byte* signals);

    [LibraryImport("libc", EntryPoint = "sigfillset")]
    private static unsafe partial int FillSignals(byte* signals);

    [LibraryImport("libc", EntryPoint = "sigemptyset")]
    private static unsafe partial int EmptySignals(byte* signals);

    [LibraryImport("libc", EntryPoint = "waitid", SetLastError = true)]
    private static partial int WaitId(int kind, int id, ref byte information, int options);

    [LibraryImport("libc", EntryPoint = "waitpid", SetLastError = true)]
    private static partial int WaitPid(int id, ref int status, int options);

    [LibraryImport("libc", EntryPoint = "kill")]
    private static partial int SendSignal(int id, int signal);
}
