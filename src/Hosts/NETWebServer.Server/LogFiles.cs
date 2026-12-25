using NETWebServer.Logging;

namespace NETWebServer.Server;

/// <summary>Finds out whether two paths in the configuration mean the same file.</summary>
internal static class LogFiles
{
    private const int MaxLinks = 40;

    public static StringComparer Comparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>The path with every symbolic link resolved. Call it when the file exists. Other targets have only one name.</summary>
    public static string Identity(string path) => path == MainSettings.Console || SyslogAddress.IsOne(path) ? path : Resolve(Path.GetFullPath(path), 0);

    private static string Resolve(string path, int links)
    {
        string current = Path.GetPathRoot(path)!;
        foreach (string part in path[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            string next = Path.Combine(current, part);
            FileSystemInfo item = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            current = item.LinkTarget is null || links >= MaxLinks
                ? next
                : Resolve(Path.GetFullPath(item.LinkTarget, current), links + 1);
        }

        return current;
    }
}
