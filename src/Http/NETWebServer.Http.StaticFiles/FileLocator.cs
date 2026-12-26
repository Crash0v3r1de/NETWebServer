using System.Buffers;
using System.Text;
using System.Text.Unicode;
using Microsoft.Win32.SafeHandles;
using NETWebServer.Platform;

namespace NETWebServer.Http.StaticFiles;

internal enum LinkPolicy
{
    /// <summary>Links may lead to other places under the root. The default.</summary>
    WithinRoot,

    /// <summary>Links may lead anywhere.</summary>
    Anywhere,

    /// <summary>No links.</summary>
    None,
}

/// <summary>An open file, or the reason why there is none. Dispose it after use.</summary>
internal sealed class ServedFile : IDisposable
{
    private readonly Action<ServedFile>? _release;

    public ServedFile(OpenError error)
    {
        Error = error;
    }

    public ServedFile(SafeFileHandle handle, FileFacts facts, Action<ServedFile>? release = null)
    {
        Handle = handle;
        Facts = facts;
        _release = release;
        ETag = Encoding.ASCII.GetBytes($"\"{facts.ModifiedTicks:x}-{facts.Length:x}\"");
    }

    public OpenError Error { get; }

    public SafeFileHandle? Handle { get; }

    public FileFacts Facts { get; }

    /// <summary>The path without links. Null if the file has none any more.</summary>
    public string? RealPath => Handle is null ? null : ContentFile.RealPath(Handle);

    public byte[] ETag { get; } = [];

    public bool IsFile => Handle is not null && !Facts.IsDirectory;

    public bool IsDirectory => Handle is not null && Facts.IsDirectory;

    public void Dispose()
    {
        if (_release is not null)
        {
            _release(this);
        }
        else
        {
            Handle?.Dispose();
        }
    }
}

/// <summary>
/// Turns a root and a request path into an open file. This is the one place that decides which
/// files a client can reach.
/// </summary>
internal sealed class FileLocator(LinkPolicy links, bool dotFiles)
{
    private const int MaxPathBytes = 4096;

    // A colon opens another stream of the same file, a backslash is a separator, and the others can
    // never be in a name.
    private static readonly System.Buffers.SearchValues<char> NotOnWindows = System.Buffers.SearchValues.Create("\\:*?\"<>|");

    // Where the root was a moment ago, so that it need not be opened for every file.
    private const long RootValidMs = 1000;
    private Root? _root;

    /// <summary>A character that is the same for locators with the same rules.</summary>
    public char Rules { get; } = (char)('0' + ((int)links * 2) + (dotFiles ? 1 : 0));

    /// <summary>Opens the file for a path below a root. The result says why if there is none.</summary>
    public ServedFile Open(string root, ReadOnlySpan<byte> path) =>
        NameOf(root, path) is { } name ? Open(root, name) : new ServedFile(OpenError.NotFound);

    /// <summary>Works out the full name, or returns null if the client may not ask for it.</summary>
    /// <param name="root">The absolute directory.</param>
    /// <param name="path">The rest, starting with a slash.</param>
    public string? NameOf(string root, ReadOnlySpan<byte> path)
    {
        if (path.Length > MaxPathBytes || path.Contains((byte)0))
        {
            return null;
        }

        // There are never more characters than bytes.
        Span<char> text = path.Length <= 256 ? stackalloc char[256] : new char[path.Length];
        if (Utf8.ToUtf16(path, text, out _, out int length, replaceInvalidSequences: false) != OperationStatus.Done)
        {
            return null;
        }

        text = text[..length];
        bool windows = OperatingSystem.IsWindows();
        foreach (Range part in ((ReadOnlySpan<char>)text).Split('/'))
        {
            ReadOnlySpan<char> name = text[part];
            if (name.IsEmpty)
            {
                continue;
            }

            if (name is "." or ".." || (name[0] == '.' && !dotFiles && name is not ".well-known"))
            {
                return null;
            }

            if (windows && (name.ContainsAny(NotOnWindows) || name[^1] is '.' or ' '))
            {
                return null;
            }
        }

        text = text.Trim('/');
        if (text.Length == 0)
        {
            return root;
        }

        if (windows)
        {
            text.Replace('/', '\\');
        }

        return ContentFile.Join(root, text);
    }

    /// <summary>Opens a name that <see cref="NameOf"/> has returned, and checks what was opened.</summary>
    public ServedFile Open(string root, string name, Action<ServedFile>? release = null)
    {
        OpenError error = ContentFile.TryOpen(name, out SafeFileHandle? handle, out FileFacts facts, out bool withoutLinks);
        if (error != OpenError.None)
        {
            return new ServedFile(error);
        }

        bool ok = false;
        try
        {
            if (withoutLinks || IsBelowKnownRoot(root, name, handle!) || (ContentFile.RealPath(handle!) is { } real && IsAllowed(root, name, real)))
            {
                ok = true;
                return new ServedFile(handle!, facts, release);
            }

            return new ServedFile(OpenError.NotFound);
        }
        finally
        {
            if (!ok)
            {
                handle!.Dispose();
            }
        }
    }

    /// <summary>
    /// The usual case without opening the root: the file is exactly where its name says. If the root
    /// has moved since, the places differ and everything is checked again.
    /// </summary>
    private bool IsBelowKnownRoot(string root, string name, SafeFileHandle handle) =>
        Volatile.Read(ref _root) is { } known && known.Path == root && Environment.TickCount64 - known.SeenAt < RootValidMs
        && ContentFile.IsAt(handle, known.Place, RelativeOf(root, name));

    private static ReadOnlySpan<char> RelativeOf(string root, string name) =>
        name.Length > root.Length ? name.AsSpan(root.Length).TrimStart(Path.DirectorySeparatorChar) : default;

    private bool IsAllowed(string root, string name, string real)
    {
        // The root itself may be reached through links: that is the administrator's choice.
        if (ContentFile.TryOpen(root, out SafeFileHandle? handle, out _) != OpenError.None)
        {
            return false;
        }

        string? realRoot;
        string? place;
        using (handle)
        {
            realRoot = ContentFile.RealPath(handle!);
            place = ContentFile.PlaceOf(handle!);
        }

        if (realRoot is null)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(place))
        {
            Volatile.Write(ref _root, new Root(root, place, Environment.TickCount64));
        }

        string relative = RelativeOf(root, name).ToString();
        if (real == (relative.Length == 0 ? realRoot : ContentFile.Join(realRoot, relative)))
        {
            return true;
        }

        // A link is in the path, or on Windows another name for the same file.
        return links switch
        {
            LinkPolicy.None => false,
            LinkPolicy.WithinRoot => real.StartsWith(ContentFile.Join(realRoot, ""), StringComparison.Ordinal) && ContentFile.HasExactNames(realRoot, relative),
            _ => ContentFile.HasExactNames(realRoot, relative),
        };
    }

    private sealed record Root(string Path, string Place, long SeenAt);
}
