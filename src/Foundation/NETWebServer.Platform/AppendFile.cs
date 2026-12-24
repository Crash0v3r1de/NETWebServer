using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;

namespace NETWebServer.Platform;

/// <summary>
/// Opens files so that the operating system itself puts every write at the end. With
/// <see cref="FileMode.Append"/> .NET only starts at the end and then keeps its own position, so a
/// second writer, or a tool that empties the file, would lead to overwritten or torn entries.
/// </summary>
public static partial class AppendFile
{
    // The values are the same on x64 and arm64.
    private const int WriteOnly = 0x1;
    private const int Create = 0x40;
    private const int Append = 0x400;
    private const int CloseOnExec = 0x80000;

    // Logs contain addresses and URLs: not readable by everyone.
    private const int OwnerWritesGroupReads = 0b110_100_000;

    /// <summary>Opens or creates the file. Other programs may read, rename and delete it.</summary>
    public static FileStream Open(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return OpenWindows(path);
        }

        SafeFileHandle handle = OpenUnix(path, WriteOnly | Create | Append | CloseOnExec, OwnerWritesGroupReads);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException($"{Marshal.GetPInvokeErrorMessage(error)}: '{path}'", error);
        }

        return new FileStream(handle, FileAccess.Write, bufferSize: 0);
    }

    [SupportedOSPlatform("windows")]
    private static FileStream OpenWindows(string path) =>
        new FileInfo(path).Create(
            FileMode.OpenOrCreate,
            FileSystemRights.AppendData | FileSystemRights.ReadAttributes | FileSystemRights.Synchronize,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1,
            FileOptions.None,
            fileSecurity: null);

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial SafeFileHandle OpenUnix(string path, int flags, int mode);
}
