using System.Buffers;
using System.Text.Unicode;
using NETWebServer.Platform;

namespace NETWebServer.Http.StaticFiles;

/// <summary>
/// Keeps files open between requests, as <c>open_file_cache</c> asks for. Entries are checked again
/// after a while, so a changed file is seen late but never half.
/// </summary>
internal sealed class FileCache(int max, TimeSpan inactive, TimeSpan valid, bool errors) : IDisposable
{
    private readonly Lock _lock = new();

    // The key holds everything that decides what may be opened: the rules, the root and the path.
    // The same file can be allowed under one root and refused under another.
    private readonly Dictionary<string, LinkedListNode<Entry>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _byUse = new();
    private bool _disposed;

    /// <summary>Opens the file for a path below a root, like <see cref="FileLocator.Open(string, ReadOnlySpan{byte})"/>.</summary>
    public ServedFile Open(FileLocator locator, string root, ReadOnlySpan<byte> path)
    {
        char[] buffer = ArrayPool<char>.Shared.Rent(root.Length + path.Length + 2);
        try
        {
            buffer[0] = locator.Rules;
            root.CopyTo(0, buffer, 1, root.Length);
            buffer[root.Length + 1] = '\0';
            return Utf8.ToUtf16(path, buffer.AsSpan(root.Length + 2), out _, out int length, replaceInvalidSequences: false) == OperationStatus.Done
                ? Open(locator, root, path, buffer.AsSpan(0, root.Length + 2 + length))
                : new ServedFile(OpenError.NotFound);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    private ServedFile Open(FileLocator locator, string root, ReadOnlySpan<byte> path, ReadOnlySpan<char> key)
    {
        long now = Environment.TickCount64;
        lock (_lock)
        {
            if (_entries.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(key, out LinkedListNode<Entry>? node))
            {
                Entry entry = node.Value;
                if (now - entry.OpenedAt < valid.TotalMilliseconds)
                {
                    entry.UsedAt = now;
                    entry.Users++;
                    _byUse.Remove(node);
                    _byUse.AddFirst(node);
                    return entry.File;
                }

                Remove(node);
            }
        }

        return OpenNew(locator, root, path, key, now);
    }

    // A method of its own, because the lambda would otherwise allocate for files that are already open.
    private ServedFile OpenNew(FileLocator locator, string root, ReadOnlySpan<byte> path, ReadOnlySpan<char> key, long now)
    {
        // Opened outside the lock, so a slow disk stops only this request.
        if (locator.NameOf(root, path) is not { } name)
        {
            return new ServedFile(OpenError.NotFound);
        }

        var created = new Entry(key.ToString(), now);
        created.File = locator.Open(root, name, _ => Release(created));
        if (created.File.Handle is null)
        {
            // Nothing has to be closed, so everybody can use the same object.
            if (!errors || created.File.Error == OpenError.Failed)
            {
                return created.File;
            }

            created.File = new ServedFile(created.File.Error);
        }

        lock (_lock)
        {
            created.Users = 1;
            if (_disposed || _entries.ContainsKey(created.Key))
            {
                // Another request was faster. This one closes its own file after use.
                created.Removed = true;
                return created.File;
            }

            _entries.Add(created.Key, _byUse.AddFirst(created));
            while (_byUse.Last is { } last && (_entries.Count > max || now - last.Value.UsedAt > inactive.TotalMilliseconds) && last.Value != created)
            {
                Remove(last);
            }
        }

        return created.File;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            while (_byUse.First is { } first)
            {
                Remove(first);
            }
        }
    }

    private void Release(Entry entry)
    {
        lock (_lock)
        {
            if (--entry.Users > 0 || !entry.Removed)
            {
                return;
            }
        }

        entry.File.Handle?.Dispose();
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        Entry entry = node.Value;
        _entries.Remove(entry.Key);
        _byUse.Remove(node);
        entry.Removed = true;
        if (entry.Users == 0)
        {
            entry.File.Handle?.Dispose();
        }
    }

    private sealed class Entry(string key, long now)
    {
        public string Key { get; } = key;

        public ServedFile File { get; set; } = null!;

        public long OpenedAt { get; } = now;

        public long UsedAt { get; set; } = now;

        public int Users { get; set; }

        /// <summary>Whether the last user must close the file.</summary>
        public bool Removed { get; set; }
    }
}
