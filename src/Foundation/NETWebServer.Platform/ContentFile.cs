using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

[assembly: System.Runtime.CompilerServices.DisableRuntimeMarshalling]

namespace NETWebServer.Platform;

public enum OpenError
{
    None,
    NotFound,
    AccessDenied,

    /// <summary>For example too many open files.</summary>
    Failed,
}

/// <summary>What the operating system says about an open file.</summary>
public readonly record struct FileFacts(bool IsDirectory, long Length, long ModifiedSeconds, long ModifiedTicks);

/// <summary>
/// Opens content files so that the opened object itself can be checked. A check by name before or
/// after opening could be about another file, because names can change meanwhile.
/// </summary>
public static partial class ContentFile
{
    /// <summary>
    /// Opens a file or directory for reading. Pipes, devices and sockets are reported as not found.
    /// Other programs may still write, rename and delete it.
    /// </summary>
    /// <param name="path">An absolute path. On Windows it is used exactly as it is, without the usual clean-up of dots and spaces.</param>
    /// <param name="handle">The open file, or null.</param>
    /// <param name="facts">Its size and time.</param>
    public static OpenError TryOpen(string path, out SafeFileHandle? handle, out FileFacts facts) =>
        OperatingSystem.IsWindows() ? OpenWindows(path, noFollow: false, out handle, out facts) : OpenUnix(path, out handle, out facts);

    /// <summary>
    /// Like <see cref="TryOpen(string, out SafeFileHandle?, out FileFacts)"/>, and says whether the
    /// system itself has made sure that no part of the path was a link. Then the file is where its
    /// path says, and needs no further check.
    /// </summary>
    /// <param name="path">An absolute path without dot segments.</param>
    /// <param name="handle">The open file, or null.</param>
    /// <param name="facts">Its size and time.</param>
    /// <param name="withoutLinks">False if there was a link, or if this system cannot tell.</param>
    public static OpenError TryOpen(string path, out SafeFileHandle? handle, out FileFacts facts, out bool withoutLinks)
    {
        withoutLinks = false;
        if (OperatingSystem.IsLinux())
        {
            handle = OpenWithoutLinks(path, out int error);
            if (handle is not null)
            {
                withoutLinks = true;
                return CheckUnix(ref handle, out facts);
            }

            // Anything else can mean a link, an old kernel, or a container that forbids this call.
            if (error is NoEntry)
            {
                facts = default;
                return OpenError.NotFound;
            }
        }

        return TryOpen(path, out handle, out facts);
    }

    /// <summary>
    /// The real place of an open file, for <see cref="IsAt"/>. Cheaper than <see cref="RealPath"/>
    /// on Windows, because it needs no drive letter.
    /// </summary>
    public static string? PlaceOf(SafeFileHandle handle) =>
        OperatingSystem.IsWindows() ? RealPathWindows(handle, DeviceNames) : RealPathUnix(handle);

    /// <summary>Whether an open file is really at this path below a directory, with exactly these names.</summary>
    /// <param name="handle">The open file.</param>
    /// <param name="place">What <see cref="PlaceOf"/> has said about the directory.</param>
    /// <param name="relative">The rest of the path. Empty for the directory itself.</param>
    public static bool IsAt(SafeFileHandle handle, ReadOnlySpan<char> place, ReadOnlySpan<char> relative)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Matches(RealPathUnix(handle), place, relative);
        }

        Span<char> buffer = stackalloc char[512];
        uint length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, DeviceNames);
        return length > 0 && length < buffer.Length && Matches(buffer[..(int)length], place, relative);
    }

    /// <summary>
    /// Reads part of a file at once, without the way over the thread pool that finished
    /// asynchronous reads take. That is much faster if the content is in the system's cache, as with
    /// most small files. Otherwise it holds the thread until the disk has answered.
    /// </summary>
    /// <returns>How much was read. Zero at the end of the file.</returns>
    /// <exception cref="IOException">The file cannot be read.</exception>
    public static int Read(SafeFileHandle handle, Span<byte> buffer, long position)
    {
        if (!OperatingSystem.IsWindows())
        {
            return RandomAccess.Read(handle, buffer, position);
        }

        // The lowest bit of the event keeps the result away from the thread pool.
        nint finished = ReadFinished.Value!.SafeWaitHandle.DangerousGetHandle();
        var operation = new NativeOverlapped { OffsetLow = (int)position, OffsetHigh = (int)(position >> 32), EventHandle = finished | 1 };
        unsafe
        {
            fixed (byte* start = buffer)
            {
                // The system may write to both until the operation has ended, so nothing returns before.
                if (ReadFile(handle, start, (uint)buffer.Length, null, &operation) == 0)
                {
                    int error = Marshal.GetLastPInvokeError();
                    if (error is not (0 or Pending))
                    {
                        return error == EndOfFile ? 0 : throw new IOException($"error {error}");
                    }
                }

                if (GetOverlappedResult(handle, &operation, out uint count, wait: 1) == 0)
                {
                    int error = Marshal.GetLastPInvokeError();
                    return error == EndOfFile ? 0 : throw new IOException($"error {error}");
                }

                return (int)count;
            }
        }
    }

    private static bool Matches(ReadOnlySpan<char> real, ReadOnlySpan<char> place, ReadOnlySpan<char> relative)
    {
        if (!real.StartsWith(place, StringComparison.Ordinal))
        {
            return false;
        }

        ReadOnlySpan<char> rest = real[place.Length..];
        if (relative.IsEmpty)
        {
            return rest.IsEmpty;
        }

        // Only a root directory ends with a separator.
        if (place[^1] != Path.DirectorySeparatorChar)
        {
            if (rest.IsEmpty || rest[0] != Path.DirectorySeparatorChar)
            {
                return false;
            }

            rest = rest[1..];
        }

        return rest.SequenceEqual(relative);
    }

    /// <summary>
    /// The real path of an open file: without symbolic links, and on Windows with long names in
    /// their real case. Null if the file has no path any more.
    /// </summary>
    public static string? RealPath(SafeFileHandle handle) =>
        OperatingSystem.IsWindows() ? RealPathWindows(handle) : RealPathUnix(handle);

    /// <summary>
    /// Whether every name in the path is the name that the file system shows: right in case, and not
    /// a short name such as <c>PROGRA~1</c>. Other systems have only one name for a file.
    /// </summary>
    /// <param name="realRoot">The real path of the directory to start from.</param>
    /// <param name="relative">The rest, separated by backslashes. It may pass through links.</param>
    public static bool HasExactNames(string realRoot, string relative)
    {
        ArgumentNullException.ThrowIfNull(relative);
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        string current = realRoot;
        foreach (string name in relative.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            string next = Join(current, name);

            // The link itself first, then what it points to.
            if (OpenWindows(next, noFollow: true, out SafeFileHandle? link, out _) != OpenError.None)
            {
                return false;
            }

            using (link)
            {
                if (RealPathWindows(link!) != next)
                {
                    return false;
                }
            }

            if (OpenWindows(next, noFollow: false, out SafeFileHandle? target, out _) != OpenError.None)
            {
                return false;
            }

            using (target)
            {
                if (RealPathWindows(target!) is not { } real)
                {
                    return false;
                }

                current = real;
            }
        }

        return true;
    }

    /// <summary>Puts a name after a directory, which may be a root that already ends with a separator.</summary>
    public static string Join(string directory, ReadOnlySpan<char> name) =>
        string.Concat(directory, directory.EndsWith(Path.DirectorySeparatorChar) ? "" : Path.DirectorySeparatorChar.ToString(), name);

    // --- Windows ---

    private const uint GenericRead = 0x80000000;
    private const uint ShareAll = 7;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint Overlapped = 0x40000000;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint FileTypeDisk = 1;
    private const uint DirectoryAttribute = 0x10;
    private const uint DeviceNames = 2;
    private const int EndOfFile = 38;
    private const int Pending = 997;

    // One for each thread, because a thread waits for only one read at a time.
    private static readonly ThreadLocal<ManualResetEvent> ReadFinished = new(() => new ManualResetEvent(false));

    /// <summary>The form that turns off the clean-up of names. Without it, "a.txt." and "a.txt" are the same.</summary>
    private const string Verbatim = @"\\?\";

    [SupportedOSPlatform("windows")]
    private static OpenError OpenWindows(string path, bool noFollow, out SafeFileHandle? handle, out FileFacts facts)
    {
        facts = default;
        string exact = path.StartsWith(Verbatim, StringComparison.Ordinal) ? path
            : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..]
            : Verbatim + path;
        handle = CreateFile(
            exact, GenericRead, ShareAll, 0, OpenExisting, BackupSemantics | Overlapped | (noFollow ? OpenReparsePoint : 0), 0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            handle = null;
            return error switch
            {
                // Not found (file, path, drive, network, name), bad name, and a link in a circle.
                2 or 3 or 15 or 53 or 67 or 123 or 161 or 206 or 1921 => OpenError.NotFound,
                5 or 32 => OpenError.AccessDenied,
                _ => OpenError.Failed,
            };
        }

        if (GetFileType(handle) != FileTypeDisk || !GetFileInformationByHandle(handle, out WindowsFacts found))
        {
            handle.Dispose();
            handle = null;
            return OpenError.NotFound;
        }

        long ticks = DateTime.FromFileTimeUtc(((long)found.WriteTimeHigh << 32) | found.WriteTimeLow).Ticks;
        facts = new FileFacts(
            (found.Attributes & DirectoryAttribute) != 0,
            ((long)found.SizeHigh << 32) | found.SizeLow,
            (ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerSecond,
            ticks);
        return OpenError.None;
    }

    [SupportedOSPlatform("windows")]
    private static string? RealPathWindows(SafeFileHandle handle, uint form = 0)
    {
        Span<char> buffer = stackalloc char[512];
        uint length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, form);
        if (length > buffer.Length)
        {
            buffer = new char[length];
            length = GetFinalPathNameByHandle(handle, buffer, length, form);
        }

        return length == 0 || length > buffer.Length ? null : buffer[..(int)length].ToString();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct WindowsFacts
    {
        public uint Attributes;
        public ulong Created;
        public ulong Accessed;
        public uint WriteTimeLow;
        public uint WriteTimeHigh;
        public uint Volume;
        public uint SizeHigh;
        public uint SizeLow;
        public uint Links;
        public ulong Index;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetFileType(SafeFileHandle handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle handle, out WindowsFacts facts);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetFinalPathNameByHandle(SafeFileHandle handle, Span<char> path, uint length, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int ReadFile(SafeFileHandle handle, byte* buffer, uint length, uint* count, NativeOverlapped* operation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int GetOverlappedResult(SafeFileHandle handle, NativeOverlapped* operation, out uint count, int wait);

    // --- Linux ---

    private const int ReadOnlyFlags = 0x800 | 0x80000; // O_NONBLOCK, so that a pipe cannot stop the thread, and O_CLOEXEC
    private const int EmptyPath = 0x1000;
    private const uint BasicFacts = 0x7FF;
    private const int TypeMask = 0xF000;
    private const int DirectoryType = 0x4000;
    private const int RegularType = 0x8000;
    private const int NoEntry = 2;
    private const int CurrentDirectory = -100;
    private const nint OpenAt2Call = 437; // The same number on every processor.
    private const ulong ResolveWithoutLinks = 0x04;

    private static OpenError OpenUnix(string path, out SafeFileHandle? handle, out FileFacts facts)
    {
        facts = default;
        handle = Open(path, ReadOnlyFlags);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            handle = null;
            return error switch
            {
                // ENOENT, ENXIO, ENOTDIR, ENAMETOOLONG, ELOOP
                2 or 6 or 20 or 36 or 40 => OpenError.NotFound,
                1 or 13 => OpenError.AccessDenied,
                _ => OpenError.Failed,
            };
        }

        return CheckUnix(ref handle, out facts);
    }

    private static SafeFileHandle? OpenWithoutLinks(string path, out int error)
    {
        var how = new OpenHow { Flags = ReadOnlyFlags, Resolve = ResolveWithoutLinks };
        nint descriptor = OpenAt2(OpenAt2Call, CurrentDirectory, path, ref how, Marshal.SizeOf<OpenHow>());
        error = descriptor < 0 ? Marshal.GetLastPInvokeError() : 0;
        return descriptor < 0 ? null : new SafeFileHandle(descriptor, ownsHandle: true);
    }

    private static OpenError CheckUnix(ref SafeFileHandle? handle, out FileFacts facts)
    {
        facts = default;
        int type = StatX(handle!, "", EmptyPath, BasicFacts, out UnixFacts found) == 0 ? found.Mode & TypeMask : 0;
        if (type is not (DirectoryType or RegularType))
        {
            handle!.Dispose();
            handle = null;
            return OpenError.NotFound;
        }

        facts = new FileFacts(
            type == DirectoryType,
            (long)found.Size,
            found.ModifiedSeconds,
            DateTime.UnixEpoch.Ticks + found.ModifiedSeconds * TimeSpan.TicksPerSecond + found.ModifiedNanoseconds / 100);
        return OpenError.None;
    }

    private static string? RealPathUnix(SafeFileHandle handle)
    {
        Span<byte> buffer = stackalloc byte[4096];
        nint length = ReadLink($"/proc/self/fd/{handle.DangerousGetHandle()}", buffer, buffer.Length);

        // A full buffer means that the path may be cut off.
        return length <= 0 || length >= buffer.Length ? null : System.Text.Encoding.UTF8.GetString(buffer[..(int)length]);
    }

    /// <summary><c>struct statx</c>, which is the same on every processor.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct UnixFacts
    {
        [FieldOffset(28)]
        public ushort Mode;

        [FieldOffset(40)]
        public ulong Size;

        [FieldOffset(112)]
        public long ModifiedSeconds;

        [FieldOffset(120)]
        public uint ModifiedNanoseconds;
    }

    /// <summary><c>struct open_how</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow
    {
        public ulong Flags;
        public ulong Mode;
        public ulong Resolve;
    }

    // The C library has no function for openat2 of its own on the systems that are supported.
    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint OpenAt2(nint number, nint directory, string path, ref OpenHow how, nint size);

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial SafeFileHandle Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "statx", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int StatX(SafeFileHandle handle, string path, int flags, uint mask, out UnixFacts facts);

    [LibraryImport("libc", EntryPoint = "readlink", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint ReadLink(string path, Span<byte> buffer, nint length);
}
