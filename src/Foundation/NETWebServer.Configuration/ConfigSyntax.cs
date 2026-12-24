namespace NETWebServer.Configuration;

/// <summary>A directive name or parameter.</summary>
/// <param name="Value">The value after quotes and escapes are removed.</param>
/// <param name="Start">Where the raw text starts in the file, including any opening quote.</param>
/// <param name="End">Where the raw text ends, exclusive.</param>
/// <param name="Location">The same position for people.</param>
public sealed record ConfigToken(string Value, int Start, int End, ConfigLocation Location);

/// <summary>One directive, with its parameters and, for a block, the directives inside it.</summary>
public sealed class ConfigDirective
{
    internal ConfigDirective(ConfigToken name, IReadOnlyList<ConfigToken> args)
    {
        NameToken = name;
        Args = args;
    }

    public ConfigToken NameToken { get; }

    public string Name => NameToken.Value;

    public IReadOnlyList<ConfigToken> Args { get; }

    /// <summary>The directives inside the braces, or null when the directive ends with a semicolon.</summary>
    public IReadOnlyList<ConfigDirective>? Block { get; internal set; }

    public ConfigLocation Location => NameToken.Location;

    /// <summary>The position of the semicolon or opening brace.</summary>
    internal int Terminator { get; set; }

    /// <summary>The position just after the semicolon or closing brace.</summary>
    internal int End { get; set; }

    public string Arg(int index) => Args[index].Value;
}

/// <summary>One parsed file. The original text is kept, so writing it back gives the same bytes.</summary>
public sealed class ConfigFile
{
    internal ConfigFile(string path, string text, bool hasByteOrderMark, IReadOnlyList<ConfigDirective> directives)
    {
        Path = path;
        Text = text;
        HasByteOrderMark = hasByteOrderMark;
        Directives = directives;
    }

    public string Path { get; }

    public string Text { get; }

    public bool HasByteOrderMark { get; }

    public IReadOnlyList<ConfigDirective> Directives { get; }

    public byte[] ToBytes()
    {
        byte[] body = ConfigParser.StrictUtf8.GetBytes(Text);
        return HasByteOrderMark ? [0xEF, 0xBB, 0xBF, .. body] : body;
    }
}
