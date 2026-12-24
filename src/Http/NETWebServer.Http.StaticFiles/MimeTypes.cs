using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Http.StaticFiles;

/// <summary>File endings and their media types.</summary>
internal sealed class MimeTypes
{
    private const string BuiltIn = """
        text/html html htm shtml; text/css css; text/xml xml; text/plain txt log; text/markdown md; text/csv csv;
        text/javascript js mjs; text/calendar ics; text/vtt vtt; text/x-component htc;
        application/json json map; application/ld+json jsonld; application/manifest+json webmanifest;
        application/atom+xml atom; application/rss+xml rss; application/xhtml+xml xhtml; application/xslt+xml xsl;
        application/wasm wasm; application/pdf pdf; application/rtf rtf; application/zip zip; application/gzip gz;
        application/x-7z-compressed 7z; application/x-tar tar; application/x-xz xz; application/x-bzip2 bz2;
        application/java-archive jar war ear; application/epub+zip epub; application/msword doc;
        application/vnd.ms-excel xls; application/vnd.ms-powerpoint ppt;
        application/vnd.openxmlformats-officedocument.wordprocessingml.document docx;
        application/vnd.openxmlformats-officedocument.spreadsheetml.sheet xlsx;
        application/vnd.openxmlformats-officedocument.presentationml.presentation pptx;
        application/octet-stream bin exe dll deb dmg iso img msi msp msm;
        image/png png; image/jpeg jpeg jpg; image/gif gif; image/webp webp; image/avif avif; image/svg+xml svg svgz;
        image/x-icon ico; image/bmp bmp; image/tiff tif tiff; image/jxl jxl;
        font/woff woff; font/woff2 woff2; font/ttf ttf; font/otf otf; application/vnd.ms-fontobject eot;
        audio/mpeg mp3; audio/mp4 m4a; audio/aac aac; audio/ogg ogg oga opus; audio/flac flac; audio/wav wav; audio/midi mid midi kar;
        video/mp4 mp4 m4v; video/webm webm; video/mpeg mpeg mpg; video/quicktime mov; video/ogg ogv; video/mp2t ts;
        video/x-msvideo avi; video/3gpp 3gpp 3gp; application/vnd.apple.mpegurl m3u8; application/dash+xml mpd;
        """;

    private readonly Dictionary<string, byte[]> _types;

    private MimeTypes(Dictionary<string, byte[]> types)
    {
        _types = types;
    }

    /// <summary>Used where the configuration has no <c>types</c> block.</summary>
    public static MimeTypes Default { get; } = new(BuiltIn
        .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        .SelectMany(words => words.Skip(1).Select(ending => (ending, words[0])))
        .ToDictionary(x => x.ending, x => Encoding.ASCII.GetBytes(x.Item2), StringComparer.OrdinalIgnoreCase));

    public static MimeTypes Parse(DirectiveContext context)
    {
        var types = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (ConfigDirective entry in context.Entries)
        {
            byte[] type = Encoding.UTF8.GetBytes(entry.Name);
            if (entry.Args.Count == 0 || entry.Block is not null || !HttpSyntax.IsFieldValue(type))
            {
                context.Error(entry, "a line in \"types\" needs a media type and at least one ending");
                continue;
            }

            foreach (ConfigToken ending in entry.Args)
            {
                types[ending.Value.TrimStart('.')] = type;
            }
        }

        return new MimeTypes(types);
    }

    /// <summary>The same types with a character set added to the text types.</summary>
    public MimeTypes WithCharset(string charset) => new(_types.ToDictionary(
        t => t.Key,
        t => IsText(t.Value) ? [.. t.Value, .. Encoding.ASCII.GetBytes($"; charset={charset}")] : t.Value,
        StringComparer.OrdinalIgnoreCase));

    /// <summary>Finds the type for a path, or returns an empty value.</summary>
    public ReadOnlyMemory<byte> Find(ReadOnlySpan<byte> path)
    {
        ReadOnlySpan<byte> name = path[(path.LastIndexOf((byte)'/') + 1)..];
        int dot = name.LastIndexOf((byte)'.');
        if (dot < 0 || name.Length - dot > 32)
        {
            return default;
        }

        Span<char> ending = stackalloc char[32];
        int length = Encoding.Latin1.GetChars(name[(dot + 1)..], ending);
        return _types.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(ending[..length], out byte[]? type) ? type : default;
    }

    internal static bool IsText(ReadOnlySpan<byte> type) =>
        type.StartsWith("text/"u8) || type.SequenceEqual("application/json"u8) || type.SequenceEqual("application/rss+xml"u8);
}
