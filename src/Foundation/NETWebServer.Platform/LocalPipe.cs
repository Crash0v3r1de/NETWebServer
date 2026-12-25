using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace NETWebServer.Platform;

/// <summary>Why a pipe could not be used.</summary>
public enum PipeError
{
    None,

    /// <summary>Nobody has created it.</summary>
    NotFound,

    /// <summary>Every server end is in use. Trying again soon makes sense.</summary>
    Busy,

    /// <summary>This account may not use it.</summary>
    Denied,

    /// <summary>It was created by an account that is not expected.</summary>
    WrongOwner,

    Other,
}

/// <summary>Connects to named pipes of other programs on the same computer, without trusting them.</summary>
[SupportedOSPlatform("windows")]
public static partial class LocalPipe
{
    // Reading, writing and what is needed to look at the owner. "Generic write" would also ask for
    // the right to create server ends, which clients do not have.
    private const uint Access = 0x12019B;
    private const uint OpenExisting = 3;
    private const uint Overlapped = 0x40000000;

    // Without these two, whoever runs the other end could act as this account.
    private const uint LimitIdentity = 0x00100000;
    private const uint Anonymous = 0;

    private const int FileNotFound = 2;
    private const int AccessDenied = 5;
    private const int PipeBusy = 231;
    private const int KernelObject = 6;
    private const int OwnerInformation = 1;

    /// <summary>Connects without waiting. Returns null and the reason if that is not possible.</summary>
    /// <param name="name">The name without <c>\\.\pipe\</c>.</param>
    /// <param name="owners">Security identifiers of the accounts that may have created it.</param>
    /// <param name="error">What went wrong.</param>
    public static SafePipeHandle? TryConnect(string name, IReadOnlyList<string> owners, out PipeError error)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(owners);
        var handle = CreateFile($@"\\.\pipe\{name}", Access, 0, 0, OpenExisting, Overlapped | LimitIdentity | Anonymous, 0);
        if (handle.IsInvalid)
        {
            error = Marshal.GetLastPInvokeError() switch
            {
                FileNotFound => PipeError.NotFound,
                PipeBusy => PipeError.Busy,
                AccessDenied => PipeError.Denied,
                _ => PipeError.Other,
            };
            handle.Dispose();
            return null;
        }

        error = owners.Contains(OwnerOf(handle)) ? PipeError.None : PipeError.WrongOwner;
        if (error != PipeError.None)
        {
            handle.Dispose();
            return null;
        }

        return handle;
    }

    /// <summary>Whether something can be read, or the other end has closed.</summary>
    public static bool IsReadable(SafePipeHandle pipe, out bool ended)
    {
        ended = !PeekNamedPipe(pipe, 0, 0, 0, out uint available, 0);
        return ended || available > 0;
    }

    private static string? OwnerOf(SafePipeHandle handle)
    {
        if (GetSecurityInfo(handle, KernelObject, OwnerInformation, out nint owner, 0, 0, 0, out nint descriptor) != 0)
        {
            return null;
        }

        try
        {
            return owner == 0 ? null : new SecurityIdentifier(owner).Value;
        }
        finally
        {
            _ = LocalFree(descriptor);
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial SafePipeHandle CreateFile(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PeekNamedPipe(SafePipeHandle pipe, nint buffer, uint size, nint read, out uint available, nint left);

    [LibraryImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetSecurityInfo(SafePipeHandle handle, int kind, int information, out nint owner, nint group, nint access, nint audit, out nint descriptor);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint LocalFree(nint memory);
}
