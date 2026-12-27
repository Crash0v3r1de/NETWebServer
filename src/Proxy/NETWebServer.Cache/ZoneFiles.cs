using System.Globalization;
using System.IO.Enumeration;
using Microsoft.Win32.SafeHandles;

namespace NETWebServer.Cache;

/// <summary>The files of a zone. It never touches files with names that are not its own.</summary>
internal sealed class ZoneFiles(string folder, string levels)
{
    private const string Unfinished = ".tmp";
    private const int VersionLength = 16;

    private readonly int[] _levels = [.. levels.Split(':', StringSplitOptions.RemoveEmptyEntries).Select(l => l[0] - '0')];

    public static bool IsLevels(string text) => text.Split(':') is { Length: <= 3 } all && Array.TrueForAll(all, l => l is "1" or "2");

    /// <summary>As in nginx, the names of the folders come from the end of the hash.</summary>
    public string PathOf(CacheKey key, long version)
    {
        string name = key.ToString();
        string path = folder;
        int end = name.Length;
        foreach (int length in _levels)
        {
            path = Path.Combine(path, name[(end - length)..end]);
            end -= length;
        }

        return Path.Combine(path, $"{name}.{version.ToString("x16", CultureInfo.InvariantCulture)}");
    }

    public static string UnfinishedPathOf(string path) => path + Unfinished;

    public static SafeFileHandle Create(string path, long expected)
    {
        try
        {
            return Open();
        }
        catch (Exception e) when (e is DirectoryNotFoundException or FileNotFoundException)
        {
            // On Linux it is the file that was not found, if somebody else creates the folder at this moment.
            CreateFolder(Path.GetDirectoryName(path)!);
            return Open();
        }

        // Deleting and renaming stay possible while it is open, as they always are on Linux.
        SafeFileHandle Open() =>
            File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous, Math.Max(expected, 0));
    }

    /// <summary>Other accounts must not read what clients of the server may see only after signing in.</summary>
    public static void CreateFolder(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public static SafeFileHandle OpenToRead(string path) =>
        File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);

    // Linux has no asynchronous reads from the page cache. .NET would only move the same blocking
    // call to another thread.
    public static ValueTask<int> ReadAsync(SafeFileHandle file, long position, Memory<byte> buffer) =>
        OperatingSystem.IsWindows() ? RandomAccess.ReadAsync(file, buffer, position) : new ValueTask<int>(RandomAccess.Read(file, buffer.Span, position));

    public static async ValueTask WriteAsync(SafeFileHandle file, long position, ReadOnlyMemory<byte> data)
    {
        if (OperatingSystem.IsWindows())
        {
            await RandomAccess.WriteAsync(file, data, position).ConfigureAwait(false);
        }
        else
        {
            RandomAccess.Write(file, data.Span, position);
        }
    }

    /// <summary>Fills the whole buffer. Returns false if the file ends before.</summary>
    public static async ValueTask<bool> FillAsync(SafeFileHandle file, long position, Memory<byte> buffer)
    {
        while (!buffer.IsEmpty)
        {
            int count = await ReadAsync(file, position, buffer).ConfigureAwait(false);
            if (count == 0)
            {
                return false;
            }

            position += count;
            buffer = buffer[count..];
        }

        return true;
    }

    /// <summary>Returns null if it worked or the file was gone already, or else the problem.</summary>
    public static string? Delete(string path)
    {
        try
        {
            File.Delete(path);
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }
    }

    /// <summary>Every file of the zone, with its size. Files that were never finished are deleted.</summary>
    /// <param name="before">Only versions below this can be left from an earlier process. The time of a file is not exact enough to tell.</param>
    public IEnumerable<(CacheKey Key, long Version, long Bytes)> All(long before)
    {
        var all = new FileSystemEnumerable<(string Name, string? Path, long Bytes)>(
            folder,
            (ref FileSystemEntry e) =>
            {
                bool isUnfinished = e.FileName.EndsWith(Unfinished, StringComparison.Ordinal);
                return (e.FileName.ToString(), isUnfinished ? e.ToFullPath() : null, e.Length);
            },
            new EnumerationOptions { RecurseSubdirectories = _levels.Length > 0, MaxRecursionDepth = _levels.Length, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
        {
            ShouldIncludePredicate = (ref FileSystemEntry e) => !e.IsDirectory,
        };
        foreach ((string name, string? path, long bytes) in all)
        {
            ReadOnlySpan<char> rest = path is null ? name : name.AsSpan(0, name.Length - Unfinished.Length);
            if (rest.Length != CacheKey.NameLength + 1 + VersionLength || rest[CacheKey.NameLength] != '.'
                || !CacheKey.TryParse(rest[..CacheKey.NameLength], out CacheKey key)
                || !long.TryParse(rest[(CacheKey.NameLength + 1)..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long version)
                || version >= before)
            {
                continue;
            }

            if (path is not null)
            {
                Delete(path);
                continue;
            }

            yield return (key, version, bytes);
        }
    }

    /// <summary>The free space where the folder is, or null if the system does not tell.</summary>
    public long? FreeBytes
    {
        get
        {
            try
            {
                return new DriveInfo(folder).AvailableFreeSpace;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }
    }
}
