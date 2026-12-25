using System.Text;
using Microsoft.Win32.SafeHandles;
using NETWebServer.Platform;

namespace NETWebServer.Proxy;

/// <summary>
/// Decides whether a file may be run as a script. PHP can be set up in ways that run code from an
/// uploaded picture (<c>/upload/cat.jpg/x.php</c>), so this does not depend on PHP's settings.
/// </summary>
internal static class ScriptCheck
{
    /// <summary>Returns null if the file may run, or the reason why not.</summary>
    /// <param name="file">The absolute path of the script.</param>
    /// <param name="root">The document root.</param>
    /// <param name="extensions">The allowed endings, each with its dot.</param>
    /// <param name="denied">Folders inside the root where nothing may run, each with a separator at its end.</param>
    public static string? Refuse(ReadOnlySpan<byte> file, ReadOnlySpan<byte> root, string[] extensions, string[] denied)
    {
        if (file.Contains((byte)0) || !System.Text.Unicode.Utf8.IsValid(file))
        {
            return "its name is not valid";
        }

        string path = Native(Encoding.UTF8.GetString(file));
        string top = Native(Encoding.UTF8.GetString(root));
        if (!Path.IsPathFullyQualified(path) || !Path.IsPathFullyQualified(top))
        {
            return "its path is not absolute";
        }

        // The first two characters may be a drive, and no other colon can be part of a name on Windows.
        if (path.Split(Path.DirectorySeparatorChar).Any(name => name is "." or "..")
            || (OperatingSystem.IsWindows() && path.AsSpan(2).ContainsAny(":*?\"<>|")))
        {
            return "its path is not in its simplest form";
        }

        if (!HasExtension(path, extensions))
        {
            return "its name does not have an allowed ending (\"fastcgi_script_extensions\")";
        }

        if (RealPath(top, out _) is not { } realRoot)
        {
            return "the document root does not exist";
        }

        if (RealPath(path, out bool isFile) is not { } real || !isFile)
        {
            return "there is no such file";
        }

        // Links may lead to other places inside the root, but not out of it and not to other kinds of files.
        if (!real.StartsWith(ContentFile.Join(realRoot, ""), StringComparison.Ordinal) || !HasExtension(real, extensions))
        {
            return "it is a link to a file that must not be run";
        }

        // The real place counts, so that a link does not lead around the rule.
        string inside = real[ContentFile.Join(realRoot, "").Length..];
        if (Array.Exists(denied, d => inside.StartsWith(d, StringComparison.OrdinalIgnoreCase)))
        {
            return "it is in a folder where no script may run (\"php_deny\")";
        }

        // Rules about paths compare names exactly, so the file must not answer to other names as well.
        string start = ContentFile.Join(top, "");
        bool isExact = path.StartsWith(start, StringComparison.Ordinal)
            ? ContentFile.HasExactNames(realRoot, path[start.Length..])
            : real.EndsWith(path, StringComparison.Ordinal);
        return isExact ? null : "its name is not written as on the disk";
    }

    private static string Native(string path) => OperatingSystem.IsWindows() ? path.Replace('/', '\\') : path;

    private static bool HasExtension(string path, string[] extensions) =>
        Array.Exists(extensions, e => path.EndsWith(e, StringComparison.Ordinal));

    private static string? RealPath(string path, out bool isFile)
    {
        isFile = false;
        if (ContentFile.TryOpen(path, out SafeFileHandle? handle, out FileFacts facts) != OpenError.None)
        {
            return null;
        }

        using (handle)
        {
            isFile = !facts.IsDirectory;
            return ContentFile.RealPath(handle!);
        }
    }
}
