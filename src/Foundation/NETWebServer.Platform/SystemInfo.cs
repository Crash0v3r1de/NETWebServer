using System.Globalization;
using System.Runtime.InteropServices;

namespace NETWebServer.Platform;

/// <summary>Facts about the operating system that decide what the server can offer.</summary>
public static class SystemInfo
{
    /// <summary>Windows 10 version 1809 and Windows Server 2019.</summary>
    public const int MinimumWindowsBuild = 17763;

    private const int FirstTls13WindowsBuild = 20348;

    /// <summary>False on Windows older than the minimum version.</summary>
    public static bool IsSupported =>
        !OperatingSystem.IsWindows() || OperatingSystem.IsWindowsVersionAtLeast(10, 0, MinimumWindowsBuild);

    /// <summary>Windows 10 and Server 2019 cannot use TLS 1.3, because Windows does not provide it there.</summary>
    public static bool HasTls13 =>
        !OperatingSystem.IsWindows() || OperatingSystem.IsWindowsVersionAtLeast(10, 0, FirstTls13WindowsBuild);

    public static string Description =>
        $"{RuntimeInformation.OSDescription.Trim()} {RuntimeInformation.OSArchitecture}, {RuntimeInformation.FrameworkDescription}";

    /// <summary>How many files and sockets this process may open, or null when there is no fixed limit.</summary>
    public static long? OpenFileLimit
    {
        get
        {
            const string Limits = "/proc/self/limits";
            if (OperatingSystem.IsWindows() || !File.Exists(Limits))
            {
                return null;
            }

            foreach (string line in File.ReadLines(Limits))
            {
                if (line.StartsWith("Max open files", StringComparison.Ordinal))
                {
                    string soft = line["Max open files".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
                    return long.TryParse(soft, NumberStyles.None, CultureInfo.InvariantCulture, out long value) ? value : null;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Environment variables that change the .NET runtime or OpenSSL. They cannot be switched off,
    /// so the server reports them. It never takes its own settings from the environment.
    /// </summary>
    public static IReadOnlyList<string> RuntimeOverrides =>
    [
        .. Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Where(name => name.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase) || name is "OPENSSL_CONF" or "OPENSSL_MODULES")
            .Order(StringComparer.Ordinal),
    ];

    /// <summary>Memory the process may use: the machine's, or less inside a container.</summary>
    public static long AvailableMemory => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
}
