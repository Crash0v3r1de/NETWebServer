namespace NETWebServer.PhpHost;

/// <summary>
/// Tries to read what belongs to the web server and to other pools. This runs under the account
/// of the pool, so it shows what a script could do, whatever the permissions look like.
/// </summary>
internal static class IsolationCheck
{
    /// <summary>Returns what can be read or written although it must not be, or null if all is well.</summary>
    public static string? Run(HostOptions options)
    {
        string own = Path.GetFullPath(options.ConfigPath);
        string pools = Path.GetDirectoryName(own)!;
        string configuration = Path.GetDirectoryName(pools) ?? pools;
        if (CanWrite(own))
        {
            return $"it can change its own configuration \"{own}\"";
        }

        if (CanRead(Path.Combine(configuration, "netwebserver.conf")) is { } main)
        {
            return main;
        }

        // The data of the web server: next to the configuration on Windows, in fixed places on Linux.
        string[] folders = OperatingSystem.IsWindows()
            ? [configuration, pools, .. new[] { "logs", "run", "temp", "php" }.Select(n => Path.Combine(options.Prefix, n))]
            : [configuration, pools, "/var/lib/netwebserver", "/var/log/netwebserver", "/run/netwebserver"];
        return folders.Select(CanList).FirstOrDefault(p => p is not null);
    }

    private static string? CanRead(string file)
    {
        try
        {
            File.OpenHandle(file).Dispose();
            return $"it can read \"{file}\"";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool CanWrite(string file)
    {
        try
        {
            File.OpenHandle(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? CanList(string folder)
    {
        try
        {
            foreach (string _ in Directory.EnumerateFileSystemEntries(folder))
            {
                break;
            }

            return $"it can look into \"{folder}\"";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
