namespace NETWebServer.Cache;

/// <summary>The settings of one cache folder. Never changes.</summary>
/// <param name="Name">The name that the configuration uses for it.</param>
/// <param name="Folder">The full path.</param>
public sealed record ZoneOptions(string Name, string Folder)
{
    /// <summary>What one entry costs in memory, besides content that is kept there.</summary>
    public const int BytesPerEntry = 256;

    /// <summary>The length of the folder names on each level.</summary>
    public string Levels { get; init; } = "";

    /// <summary>The memory for the list of entries.</summary>
    public long IndexBytes { get; init; }

    /// <summary>The memory for small responses that are used often.</summary>
    public long MemoryBytes { get; init; }

    /// <summary>The most bytes in files. Zero means no limit.</summary>
    public long MaxBytes { get; init; }

    /// <summary>What must stay free on the disk.</summary>
    public long MinFreeBytes { get; init; }

    /// <summary>Entries that nobody asked for in this time are deleted, whether they are fresh or not.</summary>
    public long InactiveSeconds { get; init; } = 600;

    /// <summary>Whether a text such as <c>1:2</c> describes folder levels.</summary>
    public static bool IsLevels(string text) => ZoneFiles.IsLevels(text);

    public long MaxEntries => Math.Max(IndexBytes / BytesPerEntry, 16);

    /// <summary>One response must not push out everything else, and one without an end must not fill the disk.</summary>
    public long MaxObjectBytes => MaxBytes == 0 ? 1L << 30 : Math.Min(Math.Max(MaxBytes / 4, 64 * 1024), 1L << 30);
}
