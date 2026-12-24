using System.Text;
using NETWebServer.Configuration;

namespace NETWebServer.Http.StaticFiles;

/// <summary>A directory or file name that may contain variables.</summary>
internal sealed class PathTemplate
{
    private readonly ValueTemplate _template;
    private readonly string _prefix;
    private readonly string? _constant;

    private PathTemplate(ValueTemplate template, string prefix, string? constant)
    {
        _template = template;
        _prefix = prefix;
        _constant = constant;
    }

    public static PathTemplate? Parse(DirectiveContext context, int arg)
    {
        string text = context.Arg(arg);
        string prefix = context.Document.Prefix;
        if (ValueTemplate.Compile(context, arg) is not { } template)
        {
            return null;
        }

        if (template.IsConstant)
        {
            string full = context.Document.ResolvePath(text);
            bool endsWithSlash = text.EndsWith('/') || text.EndsWith(Path.DirectorySeparatorChar);
            string trimmed = Path.TrimEndingDirectorySeparator(full);
            return new PathTemplate(template, prefix, trimmed) { EndsWithSlash = endsWithSlash };
        }

        return new PathTemplate(template, prefix, null) { EndsWithSlash = text.EndsWith('/') };
    }

    public bool EndsWithSlash { get; private init; }

    public bool IsConstant => _constant is not null;

    /// <summary>The absolute path. Null if a variable tries to leave the place that the configuration names.</summary>
    public string? Evaluate(HttpExchange exchange)
    {
        if (_constant is not null)
        {
            return _constant;
        }

        ReadOnlySpan<byte> bytes = _template.Evaluate(exchange).Span;
        if (bytes.IsEmpty || bytes.Contains((byte)0) || !System.Text.Unicode.Utf8.IsValid(bytes))
        {
            return null;
        }

        string text = Encoding.UTF8.GetString(bytes);
        foreach (string part in text.Split('/', '\\'))
        {
            if (part is ".." or ".")
            {
                return null;
            }
        }

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(text, _prefix));
    }
}

/// <summary>Settings of the static file directives in one block.</summary>
internal sealed class StaticSettings : IConfigSettings
{
    private MimeTypes? _types;
    private string? _charset;
    private bool? _dotFiles;
    private LinkPolicy? _links;

    public PathTemplate? Root { get; set; }

    /// <summary>Not inherited: it belongs to the path of its own location.</summary>
    public PathTemplate? Alias { get; set; }

    public List<ValueTemplate>? Index { get; set; }

    public TryFiles? TryFiles { get; set; }

    public bool? AutoIndex { get; set; }

    public bool? AutoIndexJson { get; set; }

    public bool? AutoIndexExactSize { get; set; }

    public bool? GzipStatic { get; set; }

    public bool? BrotliStatic { get; set; }

    public FileCache? Cache { get; set; }

    public string DefaultRoot { get; set; } = "";

    /// <summary>The types with the character set of this block. Ready after inheritance.</summary>
    public MimeTypes Types { get; private set; } = MimeTypes.Default;

    public FileLocator Locator { get; private set; } = null!;

    public void SetTypes(MimeTypes types) => _types = types;

    public void SetCharset(string charset) => _charset = charset;

    public void SetDotFiles(bool value) => _dotFiles = value;

    public void SetLinks(LinkPolicy value) => _links = value;

    public void InheritFrom(IConfigSettings? outer)
    {
        var from = (StaticSettings?)outer;
        DefaultRoot = from?.DefaultRoot ?? DefaultRoot;
        Root ??= from?.Root;
        Index ??= from?.Index;
        AutoIndex ??= from?.AutoIndex ?? false;
        AutoIndexJson ??= from?.AutoIndexJson ?? false;
        AutoIndexExactSize ??= from?.AutoIndexExactSize ?? true;
        GzipStatic ??= from?.GzipStatic ?? false;
        BrotliStatic ??= from?.BrotliStatic ?? false;
        _dotFiles ??= from?._dotFiles ?? false;
        _links ??= from?._links ?? LinkPolicy.WithinRoot;
        bool sameTypes = _types is null && _charset is null && from is not null;
        _types ??= from?._types ?? MimeTypes.Default;
        _charset ??= from?._charset ?? "off";
        Types = sameTypes ? from!.Types : _charset == "off" ? _types : _types.WithCharset(_charset);
        Locator = from is not null && from._links == _links && from._dotFiles == _dotFiles ? from.Locator : new FileLocator(_links.Value, _dotFiles.Value);
    }
}

/// <summary>A <c>try_files</c> directive.</summary>
/// <param name="Candidates">Paths that are used if they exist. One that ends with a slash must be a directory.</param>
/// <param name="Last">The path to go to otherwise, or null.</param>
/// <param name="Query">The query for that path, or null.</param>
/// <param name="Named">The named location to go to otherwise, or null.</param>
/// <param name="Status">The status to answer with otherwise.</param>
internal sealed record TryFiles(ValueTemplate[] Candidates, ValueTemplate? Last, ValueTemplate? Query, string? Named, int Status);
