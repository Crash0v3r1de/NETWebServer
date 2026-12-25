using System.Text;
using NETWebServer.Cache;
using NETWebServer.Http;

namespace NETWebServer.Server;

/// <summary>What <c>netwebserver -s purge</c> deletes.</summary>
/// <param name="Zone">The name of the cache.</param>
/// <param name="Kind">How the text is compared.</param>
/// <param name="Text">A key, the start of one, or a tag. Empty for everything.</param>
internal sealed record PurgeRequest(string Zone, PurgeKind Kind, string Text)
{
    public const string Word = "purge ";
    public const string Usage = "purge needs the name of a cache, and then \"all\", \"key TEXT\", \"prefix TEXT\" or \"tag TEXT\"";

    /// <summary>In UTF-8, with the names around it.</summary>
    public const int MaxBytes = 16 * 1024;

    /// <summary>The form on the control socket, on one line.</summary>
    public override string ToString() => $"{Word}{Zone} {Kind.ToString().ToLowerInvariant()}{(Kind == PurgeKind.All ? "" : " " + Text)}";

    /// <summary>Reads that form. Returns null if it is not valid.</summary>
    public static PurgeRequest? Parse(string line)
    {
        // A line break would end the command early, and the rest would be lost without a word.
        if (!line.StartsWith(Word, StringComparison.Ordinal) || line.Any(char.IsControl) || Encoding.UTF8.GetByteCount(line) >= MaxBytes)
        {
            return null;
        }

        string[] parts = line.Split(' ', 4);
        PurgeKind? kind = parts.ElementAtOrDefault(2) switch
        {
            "all" => PurgeKind.All,
            "key" => PurgeKind.Key,
            "prefix" => PurgeKind.Prefix,
            "tag" => PurgeKind.Tag,
            _ => null,
        };
        bool hasText = parts.Length == 4 && parts[3].Length > 0;
        return kind is null || parts[1].Length == 0 || hasText == (kind == PurgeKind.All) || (kind == PurgeKind.Tag && parts[3].Contains(' ', StringComparison.Ordinal))
            ? null
            : new PurgeRequest(parts[1], kind.Value, hasText ? parts[3] : "");
    }

    /// <summary>Deletes the entries. It may take long, because it can read many files.</summary>
    /// <returns>How many there were, or null if there is no such cache.</returns>
    public long? Run(SharedResources resources)
    {
        CacheZone[] zones = [.. resources.All<CacheZone>().Where(z => z.Options.Name == Zone)];
        return zones.Length == 0 ? null : zones.Sum(z => z.Purge(Kind, Encoding.UTF8.GetBytes(Text)));
    }
}
