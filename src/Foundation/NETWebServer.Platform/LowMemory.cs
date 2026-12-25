using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace NETWebServer.Platform;

/// <summary>
/// Keeps memory outside .NET small on Linux. Everything here only saves memory: when a library or a
/// function is missing, the server works without it.
/// </summary>
public static unsafe partial class LowMemory
{
    // From the public OpenSSL headers. The values are the same in OpenSSL 1.1.1, 3 and 4.
    private const int ClassTlsContext = 1;
    private const int ControlMode = 33;
    private const int ReleaseBuffers = 0x10;

    private static readonly Lazy<bool> Small = new(StartSmallTls);

    // OpenSSL passes nothing to its callback that could lead to an object.
    private static readonly OpenSslState State = new();

    /// <summary>How many TLS contexts release their buffers.</summary>
    public static long SmallTlsContexts => Interlocked.Read(ref State.Contexts);

    /// <summary>
    /// Makes OpenSSL free the two 16 KB buffers of a TLS connection while the connection waits. .NET
    /// has no setting for it, but OpenSSL can report each new TLS context, also those that .NET makes,
    /// and the option is set there. Call it before the first encrypted connection. Contexts of all
    /// parts of the process get the option.
    /// </summary>
    /// <returns>False when this system has no OpenSSL or the option cannot be set.</returns>
    public static bool UseSmallTls() => Small.Value;

    /// <summary>
    /// Gives free native memory back to the system. The C library otherwise keeps it after many
    /// connections have ended. This can take many milliseconds.
    /// </summary>
    public static void ReturnFree()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            _ = Trim(0);
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            // Only glibc has this function. Others, such as musl, return memory on their own.
        }
    }

    private static bool StartSmallTls()
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        try
        {
            return LoadedOpenSsl() is { } path
                && NativeLibrary.TryLoad(path, out nint library)
                && NativeLibrary.TryGetExport(library, "SSL_CTX_ctrl", out nint control)
                && NativeLibrary.TryGetExport(library, "CRYPTO_get_ex_new_index", out nint watch)
                && Watch(control, watch);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or TypeInitializationException or DllNotFoundException)
        {
            return false;
        }
    }

    private static bool Watch(nint control, nint watch)
    {
        State.ControlContext = (delegate* unmanaged[Cdecl]<nint, int, nint, nint, nint>)control;
        var register = (delegate* unmanaged[Cdecl]<int, nint, nint, delegate* unmanaged[Cdecl]<nint, nint, nint, int, nint, nint, void>, nint, nint, int>)watch;
        return register(ClassTlsContext, 0, 0, &OnNewContext, 0, 0) >= 0;
    }

    /// <summary>The file .NET itself uses. A second version in the same process would not help.</summary>
    [UnsupportedOSPlatform("windows")]
    private static string? LoadedOpenSsl()
    {
        // Makes .NET load OpenSSL now.
        _ = SafeEvpPKeyHandle.OpenSslVersion;
        foreach (string line in File.ReadLines("/proc/self/maps"))
        {
            int start = line.IndexOf('/', StringComparison.Ordinal);
            if (start >= 0 && Path.GetFileName(line.AsSpan(start)).StartsWith("libssl.so", StringComparison.Ordinal))
            {
                return line[start..];
            }
        }

        return null;
    }

    /// <summary>OpenSSL calls this at the end of making a context, before anybody else has it.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNewContext(nint context, nint value, nint data, int index, nint number, nint argument)
    {
        if ((State.ControlContext(context, ControlMode, ReleaseBuffers, 0) & ReleaseBuffers) != 0)
        {
            Interlocked.Increment(ref State.Contexts);
        }
    }

    [LibraryImport("libc", EntryPoint = "malloc_trim")]
    private static partial int Trim(nuint keep);

    private sealed class OpenSslState
    {
        public delegate* unmanaged[Cdecl]<nint, int, nint, nint, nint> ControlContext;
        public long Contexts;
    }
}
