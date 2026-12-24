using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace NETWebServer.Platform;

/// <summary>
/// Runs the program as a Windows service. .NET has this only in a package, and it needs just a few
/// functions of the system.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsService
{
    private const uint OwnProcess = 0x10;
    private const uint AcceptStop = 0x1;
    private const uint AcceptParameterChange = 0x8;
    private const uint AcceptPreShutdown = 0x100;
    private const uint ControlStop = 1;
    private const uint ControlInterrogate = 4;
    private const uint ControlParameterChange = 6;
    private const uint ControlPreShutdown = 15;
    private const uint NoError = 0;
    private const uint NotImplemented = 120;
    private const uint ServiceSpecificError = 1066;
    private const ushort ErrorEvent = 1;
    private static readonly TimeSpan StartPatience = TimeSpan.FromSeconds(60);

    private readonly string _name;
    private readonly Func<WindowsService, int> _run;
    private nint _handle;

    private WindowsService(string name, Func<WindowsService, int> run)
    {
        _name = name;
        _run = run;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void MainCallback(uint count, nint arguments);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ControlCallback(uint control, uint type, nint data, nint context);

    private enum State : uint
    {
        Stopped = 1,
        Starting = 2,
        Stopping = 3,
        Running = 4,
    }

    /// <summary>Called on another thread when Windows wants the service to stop.</summary>
    public Action? StopRequested { get; set; }

    /// <summary>Called on another thread for <c>sc control NAME paramchange</c>.</summary>
    public Action? ReloadRequested { get; set; }

    /// <summary>Runs the function as the service. Returns when it has stopped.</summary>
    /// <param name="name">The name of the service.</param>
    /// <param name="run">The work. Its result is reported as the exit code of the service.</param>
    /// <exception cref="Win32Exception">The program was not started by the service manager.</exception>
    public static void Run(string name, Func<WindowsService, int> run)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(run);
        var service = new WindowsService(name, run);
        MainCallback main = service.Main;
        nint text = Marshal.StringToHGlobalUni(name);
        try
        {
            // A list of names and functions. It ends with an empty entry.
            if (!StartServiceCtrlDispatcher([text, Marshal.GetFunctionPointerForDelegate(main), 0, 0]))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }
        finally
        {
            Marshal.FreeHGlobal(text);
            GC.KeepAlive(main);
        }
    }

    /// <summary>Writes an error to the Windows event log. A service has no console, and its own log may not be open yet.</summary>
    public static void WriteEvent(string source, string message)
    {
        nint log = RegisterEventSource(null, source);
        if (log != 0)
        {
            _ = ReportEvent(log, ErrorEvent, 0, 0, 0, 1, 0, [message], 0);
            _ = DeregisterEventSource(log);
        }
    }

    public void Ready() => Report(State.Running, TimeSpan.Zero, 0);

    /// <param name="patience">How long Windows should wait before it takes the service for dead.</param>
    public void Stopping(TimeSpan patience) => Report(State.Stopping, patience, 0);

    private void Main(uint count, nint arguments)
    {
        ControlCallback control = Control;
        _handle = RegisterServiceCtrlHandlerEx(_name, Marshal.GetFunctionPointerForDelegate(control), 0);
        int result = 1;
        try
        {
            Report(State.Starting, StartPatience, 0);
            result = _run(this);
        }
        catch (Exception e)
        {
            // Nothing above this method could handle it.
            WriteEvent(_name, e.ToString());
        }

        Report(State.Stopped, TimeSpan.Zero, result);
        GC.KeepAlive(control);
    }

    private uint Control(uint control, uint type, nint data, nint context)
    {
        switch (control)
        {
            case ControlStop or ControlPreShutdown:
                StopRequested?.Invoke();
                return NoError;
            case ControlParameterChange:
                ReloadRequested?.Invoke();
                return NoError;
            case ControlInterrogate:
                return NoError;
            default:
                return NotImplemented;
        }
    }

    private void Report(State state, TimeSpan patience, int result)
    {
        var status = new Status
        {
            Type = OwnProcess,
            State = (uint)state,
            Accepted = state == State.Running ? AcceptStop | AcceptPreShutdown | AcceptParameterChange : 0,

            // An exit code of our own needs this general code, or Windows would not restart the service.
            ExitCode = result == 0 ? NoError : ServiceSpecificError,
            OwnExitCode = (uint)result,
            CheckPoint = state is State.Starting or State.Stopping ? 1u : 0,
            WaitHintMs = (uint)patience.TotalMilliseconds,
        };
        _ = SetServiceStatus(_handle, in status);
    }

    [LibraryImport("advapi32.dll", EntryPoint = "StartServiceCtrlDispatcherW", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool StartServiceCtrlDispatcher(nint[] table);

    [LibraryImport("advapi32.dll", EntryPoint = "RegisterServiceCtrlHandlerExW", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint RegisterServiceCtrlHandlerEx(string name, nint handler, nint context);

    [LibraryImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetServiceStatus(nint handle, in Status status);

    [LibraryImport("advapi32.dll", EntryPoint = "RegisterEventSourceW", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint RegisterEventSource(string? server, string source);

    [LibraryImport("advapi32.dll", EntryPoint = "ReportEventW", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReportEvent(
        nint log, ushort type, ushort category, uint id, nint user, ushort count, uint dataSize, string[] texts, nint data);

    [LibraryImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeregisterEventSource(nint log);

    /// <summary>SERVICE_STATUS.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Status
    {
        public uint Type;
        public uint State;
        public uint Accepted;
        public uint ExitCode;
        public uint OwnExitCode;
        public uint CheckPoint;
        public uint WaitHintMs;
    }
}
