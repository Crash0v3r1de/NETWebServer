using System.Text;
using NETWebServer.Configuration;

namespace NETWebServer.Http.StaticFiles;

/// <summary>Serves files from disk. It handles every request that no other content handler took.</summary>
public sealed class StaticFilesFeature : IHttpFeature
{
    private static readonly string[] All = ["http", "server", "location"];

    public IReadOnlyList<DirectiveSpec> Directives { get; } =
    [
        new("root", All, 1, 1, c => Of(c).Root = PathTemplate.Parse(c, 0)),
        new("alias", ["location"], 1, 1, SetAlias),
        new("index", All, 1, 32, SetIndex),
        new("try_files", ["server", "location"], 2, 32, SetTryFiles),
        new("types", All, 0, 0, c => Of(c).SetTypes(MimeTypes.Parse(c))) { HasEntries = true },
        new("charset", All, 1, 1, SetCharset),
        new("autoindex", All, 1, 1, c => Of(c).AutoIndex = c.Flag(0)),
        new("autoindex_exact_size", All, 1, 1, c => Of(c).AutoIndexExactSize = c.Flag(0)),
        new("autoindex_format", All, 1, 1, SetAutoIndexFormat),
        new("gzip_static", All, 1, 1, c => Of(c).GzipStatic = c.Flag(0)),
        new("brotli_static", All, 1, 1, c => Of(c).BrotliStatic = c.Flag(0)),
        new("disable_symlinks", All, 1, 1, SetLinks),
        new("serve_dotfiles", All, 1, 1, c => Of(c).SetDotFiles(c.Flag(0))),
        new("open_file_cache", All, 1, 2, SetCache),
        new("open_file_cache_valid", All, 1, 1, c => c.Scope.Get<CacheSettings>().Valid = c.Time(0)),
        new("open_file_cache_errors", All, 1, 1, c => c.Scope.Get<CacheSettings>().Errors = c.Flag(0)),
    ];

    public void UseDocument(ConfigDocument document, ConfigScope root)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(root);
        root.Get<StaticSettings>().DefaultRoot = document.ResolvePath("html");
    }

    public void Inherit(ConfigScope root)
    {
        ArgumentNullException.ThrowIfNull(root);
        root.Inherit<CacheSettings>();
        root.Inherit<StaticSettings>();
    }

    public void DefineVariables(HttpVariables variables)
    {
        ArgumentNullException.ThrowIfNull(variables);
        variables.Define("document_root", static (e, ref w) => Text(e.Location?.Find<StaticHandler>()?.RootOf(e), ref w));
        variables.Define("request_filename", static (e, ref w) => Text(e.Location?.Find<StaticHandler>()?.FileNameOf(e), ref w));
    }

    public void AddHandlers(ConfigScope server, ConfigScope location, HandlerSet handlers)
    {
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(handlers);
        StaticSettings settings = location.Get<StaticSettings>();
        settings.Cache = location.Get<CacheSettings>().Cache;
        var handler = new StaticHandler(settings, location.Get<HttpCoreSettings>());
        if (settings.TryFiles is { } tryFiles)
        {
            handlers.Add(Phase.PreContent, new TryFilesHandler(tryFiles, handler));
        }

        handlers.Add(Phase.Content, handler);
        handlers.Attach(handler);
        if (settings.Cache is { } cache)
        {
            handlers.Attach(cache);
        }
    }

    private static bool Text(string? value, ref Core.ByteWriter writer)
    {
        writer.Append(value ?? "");
        return !string.IsNullOrEmpty(value);
    }

    private static StaticSettings Of(DirectiveContext c) => c.Scope.Get<StaticSettings>();

    private static void SetAlias(DirectiveContext c)
    {
        if (Of(c).Root is not null)
        {
            c.Error("\"alias\" and \"root\" cannot both be set here");
            return;
        }

        HttpCoreSettings core = c.Scope.Get<HttpCoreSettings>();
        PathTemplate? alias = PathTemplate.Parse(c, 0);
        if (core.LocationModifier == "@")
        {
            c.Error("\"alias\" cannot be used in a named location");
        }
        else if (alias is { EndsWithSlash: true } && core.LocationRegex is null && core.LocationModifier != "=" && !core.LocationPath.EndsWith('/'))
        {
            // The usual mistake: /files../secret would then be looked up as /data/../secret.
            c.Error($"\"alias\" ends with a slash, so location \"{core.LocationPath}\" must end with one too");
        }

        Of(c).Alias = alias;
    }

    private static void SetIndex(DirectiveContext c)
    {
        var names = new List<ValueTemplate>();
        for (int i = 0; i < c.ArgCount; i++)
        {
            if (ValueTemplate.Compile(c, i) is { } name)
            {
                names.Add(name);
            }
        }

        Of(c).Index = names;
    }

    private static void SetTryFiles(DirectiveContext c)
    {
        var all = new List<ValueTemplate>();
        for (int i = 0; i < c.ArgCount - 1; i++)
        {
            if (ValueTemplate.Compile(c, i) is { } candidate)
            {
                all.Add(candidate);
            }
        }

        string last = c.Arg(c.ArgCount - 1);
        if (last.StartsWith('='))
        {
            if (!ConfigValue.TryParseDigits(last.AsSpan(1), out long status) || status is < 200 or > 599)
            {
                c.Error(c.ArgCount - 1, $"invalid status \"{last}\"");
            }

            Of(c).TryFiles = new TryFiles([.. all], null, null, null, (int)status);
        }
        else if (last.StartsWith('@'))
        {
            Of(c).TryFiles = new TryFiles([.. all], null, null, last, 0);
        }
        else
        {
            // Only a question mark that is written here starts a query, never one inside a value. The
            // usual "/index.php$is_args$args" means the same.
            last = last.Replace("${is_args}", "?", StringComparison.Ordinal).Replace("$is_args", "?", StringComparison.Ordinal);
            int mark = last.IndexOf('?', StringComparison.Ordinal);
            ValueTemplate? path = ValueTemplate.Compile(mark < 0 ? last : last[..mark], c, c.ArgCount - 1);
            ValueTemplate? query = mark < 0 ? null : ValueTemplate.Compile(last[(mark + 1)..], c, c.ArgCount - 1);
            Of(c).TryFiles = new TryFiles([.. all], path, query, null, 0);
        }
    }

    private static void SetCharset(DirectiveContext c)
    {
        string name = c.Arg(0);
        if (name.Length is 0 or > 64 || !Protocols.Http1.HttpSyntax.IsToken(Encoding.UTF8.GetBytes(name)))
        {
            c.Error(0, $"invalid character set \"{name}\"");
            return;
        }

        Of(c).SetCharset(name);
    }

    private static void SetAutoIndexFormat(DirectiveContext c)
    {
        if (c.Arg(0) is not ("html" or "json"))
        {
            c.Error(0, "\"autoindex_format\" must be \"html\" or \"json\"");
        }

        Of(c).AutoIndexJson = c.Arg(0) == "json";
    }

    private static void SetLinks(DirectiveContext c)
    {
        switch (c.Arg(0))
        {
            case "on":
                Of(c).SetLinks(LinkPolicy.None);
                break;
            case "off":
                Of(c).SetLinks(LinkPolicy.Anywhere);
                c.Warn("with \"disable_symlinks off\" a link can lead to any file that the server may read");
                break;
            case "outside":
                Of(c).SetLinks(LinkPolicy.WithinRoot);
                break;
            default:
                c.Error(0, "\"disable_symlinks\" must be \"on\", \"off\" or \"outside\"");
                break;
        }
    }

    private static void SetCache(DirectiveContext c)
    {
        CacheSettings settings = c.Scope.Get<CacheSettings>();
        settings.IsSet = true;
        if (c.Arg(0) == "off" && c.ArgCount == 1)
        {
            return;
        }

        for (int i = 0; i < c.ArgCount; i++)
        {
            string option = c.Arg(i);
            if (option.StartsWith("max=", StringComparison.Ordinal) && ConfigValue.TryParseDigits(option.AsSpan(4), out long max) && max is > 0 and <= 1_000_000)
            {
                settings.Max = (int)max;
            }
            else if (option.StartsWith("inactive=", StringComparison.Ordinal) && ConfigValue.TryParseTime(option[9..], out TimeSpan inactive))
            {
                settings.Inactive = inactive;
            }
            else
            {
                c.Error(i, $"invalid \"open_file_cache\" parameter \"{option}\"");
                return;
            }
        }

        if (settings.Max == 0)
        {
            c.Error("\"open_file_cache\" needs \"max=\"");
        }
    }

    /// <summary>Settings for the cache, which is created once for the block that asks for it.</summary>
    internal sealed class CacheSettings : IConfigSettings
    {
        private FileCache? _cache;

        public bool IsSet { get; set; }

        public int Max { get; set; }

        public TimeSpan Inactive { get; set; } = TimeSpan.FromSeconds(60);

        public TimeSpan? Valid { get; set; }

        public bool? Errors { get; set; }

        public FileCache? Cache => _cache;

        public void InheritFrom(IConfigSettings? outer)
        {
            var from = (CacheSettings?)outer;
            Valid ??= from?.Valid ?? TimeSpan.FromSeconds(60);
            Errors ??= from?.Errors ?? false;
            _cache = !IsSet ? from?._cache : Max == 0 ? null : new FileCache(Max, Inactive, Valid.Value, Errors.Value);
        }
    }
}
