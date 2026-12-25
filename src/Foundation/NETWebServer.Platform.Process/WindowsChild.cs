using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NETWebServer.Platform.Process;

/// <summary>A child on Windows, in a job object of its own.</summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class WindowsChild : ChildProcess
{
    private const uint UnicodeEnvironment = 0x400;
    private const uint ExtendedStartup = 0x80000;
    private const uint NoWindow = 0x08000000;
    private const int UseStandardHandles = 0x100;
    private const nint AttributeHandleList = 0x20002;
    private const nint AttributeJobList = 0x2000D;
    private const int ExtendedLimits = 9;
    private const uint LimitActiveProcesses = 0x8;
    private const uint LimitJobMemory = 0x200;
    private const uint DieOnUnhandledException = 0x400;
    private const uint KillOnClose = 0x2000;
    private const uint Inherit = 1;

    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SafeFileHandle _job;
    private readonly ProcessHandle _process;
    private readonly RegisteredWaitHandle _wait;

    public WindowsChild(ChildStart start)
    {
        _job = CreateJob(start);
        try
        {
            (nint process, int id) = Create(start, _job);
            _process = new ProcessHandle(process);
            Id = id;
        }
        catch
        {
            _job.Dispose();
            throw;
        }

        _wait = ThreadPool.RegisterWaitForSingleObject(_process, (_, _) => OnExit(), null, Timeout.Infinite, executeOnlyOnce: true);
    }

    public override Task<int> Exited => _exited.Task;

    public override long Memory
    {
        get
        {
            // PROCESS_MEMORY_COUNTERS_EX ends with the private bytes.
            const int PrivateBytes = 9;
            nuint* counters = stackalloc nuint[10];
            uint size = (uint)(10 * sizeof(nuint));
            *(uint*)counters = size;
            return !_process.SafeWaitHandle.IsClosed && GetMemory(_process.SafeWaitHandle, counters, size) ? (long)counters[PrivateBytes] : 0;
        }
    }

    public override void Kill()
    {
        if (!_job.IsClosed)
        {
            _ = TerminateJobObject(_job, 1);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // Closing the job ends everything in it.
            _job.Dispose();
            _wait.Unregister(null);
            _process.Dispose();
        }
    }

    private void OnExit()
    {
        int code = GetExitCodeProcess(_process.SafeWaitHandle, out int found) ? found : -1;

        // Whatever the program started must not live longer than the program.
        Kill();
        _exited.TrySetResult(code);
    }

    private static SafeFileHandle CreateJob(ChildStart start)
    {
        SafeFileHandle job = CreateJobObject(0, null);
        var limits = new ExtendedLimit
        {
            Flags = KillOnClose | DieOnUnhandledException
                | (start.MaxProcesses > 0 ? LimitActiveProcesses : 0)
                | (start.MemoryLimit > 0 ? LimitJobMemory : 0),
            ActiveProcesses = (uint)start.MaxProcesses,
            JobMemory = (nuint)start.MemoryLimit,
        };
        if (job.IsInvalid || !SetInformationJobObject(job, ExtendedLimits, &limits, (uint)sizeof(ExtendedLimit)))
        {
            int error = Marshal.GetLastPInvokeError();
            job.Dispose();
            throw new Win32Exception(error);
        }

        return job;
    }

    private static (nint Process, int Id) Create(ChildStart start, SafeFileHandle job)
    {
        SafeHandle[] handles = [start.Input, .. start.Inherited, .. start.Output is null ? (SafeHandle[])[] : [start.Output], job];
        var held = new bool[handles.Length];
        char[] command = $"{CommandLine.Quote([start.Program, .. start.Arguments])}\0".ToCharArray();
        char[] environment = EnvironmentBlock(start.Environment);
        void* attributes = null;
        try
        {
            nint* raw = stackalloc nint[handles.Length];
            for (int i = 0; i < handles.Length; i++)
            {
                handles[i].DangerousAddRef(ref held[i]);
                raw[i] = handles[i].DangerousGetHandle();
            }

            // The list below still decides who gets them. No other code of this process starts programs.
            for (int i = 0; i < handles.Length - 1; i++)
            {
                Check(SetHandleInformation(raw[i], Inherit, Inherit));
            }

            nuint size = 0;
            _ = InitializeProcThreadAttributeList(null, 2, 0, ref size);
            attributes = NativeMemory.AllocZeroed(size);
            Check(InitializeProcThreadAttributeList(attributes, 2, 0, ref size));
            Check(UpdateProcThreadAttribute(attributes, 0, AttributeHandleList, raw, (nuint)((handles.Length - 1) * sizeof(nint)), null, null));

            // In the job from its first instruction, so nothing can get out before the limits apply.
            Check(UpdateProcThreadAttribute(attributes, 0, AttributeJobList, raw + handles.Length - 1, (nuint)sizeof(nint), null, null));

            // The invalid handle, and not zero, is what tells PHP that it is not run from a console.
            nint output = start.Output is null ? -1 : raw[handles.Length - 2];
            var startup = new StartupInfo
            {
                Size = (uint)sizeof(StartupInfo),
                Flags = UseStandardHandles,
                Input = raw[0],
                Output = output,
                Error = output,
                Attributes = attributes,
            };
            ProcessInformation created;
            fixed (char* program = start.Program, commandLine = command, block = environment, folder = start.Folder)
            {
                Check(CreateProcess(program, commandLine, null, null, 1, UnicodeEnvironment | ExtendedStartup | NoWindow, block, folder, &startup, &created));
            }

            _ = CloseHandle(created.Thread);
            return (created.Process, created.ProcessId);
        }
        finally
        {
            if (attributes is not null)
            {
                DeleteProcThreadAttributeList(attributes);
                NativeMemory.Free(attributes);
            }

            for (int i = 0; i < handles.Length; i++)
            {
                if (held[i])
                {
                    handles[i].DangerousRelease();
                }
            }
        }
    }

    private static char[] EnvironmentBlock(IReadOnlyDictionary<string, string> variables)
    {
        var block = new StringBuilder();
        foreach ((string name, string value) in variables.OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase))
        {
            block.Append(name).Append('=').Append(value).Append('\0');
        }

        return block.Append('\0').Append('\0').ToString().ToCharArray();
    }

    private static void Check(bool ok)
    {
        if (!ok)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcess(
        char* program, char* commandLine, void* processSecurity, void* threadSecurity, int inherit, uint flags, void* environment, char* folder, StartupInfo* startup, ProcessInformation* created);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(void* list, int count, uint flags, ref nuint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateProcThreadAttribute(void* list, uint flags, nint attribute, void* value, nuint size, void* previous, void* returned);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial void DeleteProcThreadAttributeList(void* list);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetHandleInformation(nint handle, uint mask, uint flags);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial SafeFileHandle CreateJobObject(nint security, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(SafeFileHandle job, int kind, void* information, uint size);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(SafeFileHandle job, uint code);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(SafeWaitHandle process, out int code);

    [LibraryImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMemory(SafeWaitHandle process, void* counters, uint size);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    /// <summary>Lets the thread pool wait for the process.</summary>
    private sealed class ProcessHandle : WaitHandle
    {
        public ProcessHandle(nint handle) => SafeWaitHandle = new SafeWaitHandle(handle, ownsHandle: true);
    }

    /// <summary>STARTUPINFOEXW.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public uint Size;
        public nint Reserved;
        public nint Desktop;
        public nint Title;
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public int Columns;
        public int Rows;
        public int Fill;
        public int Flags;
        public short Show;
        public short ReservedSize;
        public nint ReservedData;
        public nint Input;
        public nint Output;
        public nint Error;
        public void* Attributes;
    }

    /// <summary>PROCESS_INFORMATION.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process;
        public nint Thread;
        public int ProcessId;
        public int ThreadId;
    }

    /// <summary>JOBOBJECT_EXTENDED_LIMIT_INFORMATION.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimit
    {
        public long ProcessTime;
        public long JobTime;
        public uint Flags;
        public nuint MinimumWorkingSet;
        public nuint MaximumWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority;
        public uint Scheduling;
        public fixed ulong Io[6];
        public nuint ProcessMemory;
        public nuint JobMemory;
        public nuint PeakProcessMemory;
        public nuint PeakJobMemory;
    }
}
