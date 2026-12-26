using System.Runtime.InteropServices;

namespace NETWebServer.Platform;

/// <summary>Gives memory outside .NET back on Linux. Without the function for it, the server works too.</summary>
public static partial class LowMemory
{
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

    [LibraryImport("libc", EntryPoint = "malloc_trim")]
    private static partial int Trim(nuint keep);
}
