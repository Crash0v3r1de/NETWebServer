using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Reflection;
using NETWebServer.Platform;

namespace NETWebServer.Bench.Runner;

/// <summary>Facts about this machine, without names or addresses.</summary>
internal static class MachineInfo
{
    private const string FileLimit = "Open file limit: ";
    private const string Virtual = "Virtual machine or WSL: ";
    private const string NotVirtual = "not detected";

    /// <summary>Program version with the commit, set by the build script.</summary>
    public static string Version { get; } =
        typeof(MachineInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    public static string Describe() => string.Create(CultureInfo.InvariantCulture,
        $"""
        System: {SystemInfo.Description}
        Processor: {Processor()}, {Environment.ProcessorCount} logical processors
        Memory: {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024.0 * 1024 * 1024):F1} GB
        {FileLimit}{SystemInfo.OpenFileLimit?.ToString(CultureInfo.InvariantCulture) ?? "none"}
        Wired and other network links: {string.Join(", ", Links())}
        {Virtual}{VirtualKind()}
        """);

    /// <summary>What makes a machine unfit for the full test, from its description.</summary>
    /// <param name="description">The text of <see cref="Describe"/>, perhaps from the other machine.</param>
    /// <param name="files">How many files and sockets the test needs open at once.</param>
    public static IEnumerable<string> FindProblems(string description, int files)
    {
        ArgumentNullException.ThrowIfNull(description);
        foreach (string line in description.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith(FileLimit, StringComparison.Ordinal) && long.TryParse(line[FileLimit.Length..], CultureInfo.InvariantCulture, out long limit) && limit < files)
            {
                yield return $"only {limit} files and sockets may be open, and the test needs {files}. Raise the limit, for example with \"ulimit -n\"";
            }
            else if (line.StartsWith(Virtual, StringComparison.Ordinal) && line[Virtual.Length..] != NotVirtual)
            {
                yield return $"it is {line[Virtual.Length..]}, whose network differs from real hardware: not valid for decisions";
            }
        }
    }

    private static string Processor()
    {
        if (OperatingSystem.IsLinux())
        {
            string? line = File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal));
            return line?[(line.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim() ?? "unknown";
        }

        return !OperatingSystem.IsWindows() ? "unknown" : Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) as string ?? "unknown";
    }

    private static string VirtualKind() =>
        !OperatingSystem.IsLinux() ? NotVirtual
        : File.ReadAllText("/proc/version").Contains("microsoft", StringComparison.OrdinalIgnoreCase) ? "WSL"
        : File.ReadLines("/proc/cpuinfo").Any(l => l.StartsWith("flags", StringComparison.Ordinal) && l.Contains(" hypervisor", StringComparison.Ordinal)) ? "a virtual machine"
        : NotVirtual;

    /// <summary>Type and speed only: interface names can contain a person's or company's name.</summary>
    private static IEnumerable<string> Links() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback && Speed(n) > 0)
        .Select(n => string.Create(CultureInfo.InvariantCulture, $"{n.NetworkInterfaceType} {Speed(n) / 1e9:0.###} Gbit/s")).Distinct();

    /// <summary>The interface with this address, or null.</summary>
    public static NetworkInterface? InterfaceOf(IPAddress address) => NetworkInterface.GetAllNetworkInterfaces()
        .FirstOrDefault(n => n.GetIPProperties().UnicastAddresses.Any(a => a.Address.Equals(address)));

    private static long Speed(NetworkInterface n)
    {
        try
        {
            return n.Speed;
        }
        catch (PlatformNotSupportedException)
        {
            return 0;
        }
    }
}
