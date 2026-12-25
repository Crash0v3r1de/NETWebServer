using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace NETWebServer.Platform.Process;

/// <summary>What the server end of a pipe is doing.</summary>
public enum PipeState
{
    /// <summary>A client can connect.</summary>
    Listening,

    /// <summary>A client is connected.</summary>
    Connected,

    /// <summary>No client can connect before a worker or <see cref="WorkerPipe.Reset"/> changes that.</summary>
    Closed,
}

/// <summary>
/// The server end of a named pipe that a worker gets as its standard input. This process never
/// reads or writes it. It keeps the pipe while one worker replaces another, so that clients in
/// between find the pipe and wait.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe partial class WorkerPipe : IDisposable
{
    private const uint BothDirections = 0x3;
    private const uint FirstInstance = 0x80000;
    private const uint Overlapped = 0x40000000;
    private const uint RejectRemote = 0x8;
    private const uint Unlimited = 255;
    private const int BufferBytes = 64 * 1024;
    private const int ErrorPipeListening = 536;

    /// <summary>Reading and writing, without the right to create more server ends, which "generic write" would include.</summary>
    private const int ClientRights = 0x12019B;

    private WorkerPipe(SafeFileHandle handle) => Handle = handle;

    public SafeFileHandle Handle { get; }

    public PipeState State =>
        PeekNamedPipe(Handle, null, 0, null, null, null) ? PipeState.Connected
        : Marshal.GetLastPInvokeError() == ErrorPipeListening ? PipeState.Listening
        : PipeState.Closed;

    /// <param name="name">The name without <c>\\.\pipe\</c>.</param>
    /// <param name="client">The one account, besides this one, that may connect.</param>
    /// <param name="isFirst">Whether to fail if the name is in use, so that no other program can share it.</param>
    /// <exception cref="Win32Exception">The pipe cannot be created. "Access denied" means that the name is in use.</exception>
    public static WorkerPipe Create(string name, SecurityIdentifier client, bool isFirst)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(client);
        using var self = WindowsIdentity.GetCurrent();

        // The owner is set, because clients check it, and Windows would use the administrators group for some accounts.
        var descriptor = new RawSecurityDescriptor($"O:{self.User}G:{self.User}D:P(A;;FA;;;{self.User})(A;;0x{ClientRights:x};;;{client})");
        byte[] binary = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(binary, 0);
        fixed (byte* security = binary)
        {
            var attributes = new SecurityAttributes { Size = sizeof(SecurityAttributes), Descriptor = security };
            SafeFileHandle handle = CreateNamedPipe(
                $@"\\.\pipe\{name}", BothDirections | Overlapped | (isFirst ? FirstInstance : 0), RejectRemote, Unlimited, BufferBytes, BufferBytes, 0, &attributes);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastPInvokeError();
                handle.Dispose();
                throw new Win32Exception(error);
            }

            return new WorkerPipe(handle);
        }
    }

    /// <summary>Cuts off a client whose worker is gone.</summary>
    public void Reset() => DisconnectNamedPipe(Handle);

    public void Dispose() => Handle.Dispose();

    [LibraryImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial SafeFileHandle CreateNamedPipe(
        string name, uint openMode, uint pipeMode, uint maxInstances, int outBytes, int inBytes, uint timeout, SecurityAttributes* security);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DisconnectNamedPipe(SafeFileHandle pipe);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PeekNamedPipe(SafeFileHandle pipe, void* buffer, uint size, uint* read, uint* available, uint* left);

    /// <summary>SECURITY_ATTRIBUTES.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Size;
        public void* Descriptor;
        public int Inherit;
    }
}
