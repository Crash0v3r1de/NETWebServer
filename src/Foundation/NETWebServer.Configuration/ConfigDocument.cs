using System.IO.Enumeration;

namespace NETWebServer.Configuration;

/// <summary>A main configuration file and everything it includes.</summary>
public sealed class ConfigDocument
{
    public const int MaxFiles = 4096;
    public const int MaxIncludeDepth = 16;

    private readonly Dictionary<ConfigDirective, IReadOnlyList<ConfigFile>> _includes = new(ReferenceEqualityComparer.Instance);
    private readonly List<ConfigFile> _files = [];

    private ConfigDocument(string directory, string prefix)
    {
        Directory = directory;
        Prefix = prefix;
    }

    /// <summary>The directory of the main file. Relative paths to configuration, certificates and keys start here.</summary>
    public string Directory { get; }

    /// <summary>Where all other relative paths start, such as logs and content. nginx calls it the prefix.</summary>
    public string Prefix { get; }

    public ConfigFile Main => _files[0];

    /// <summary>Every file in the order it was read. A file included twice is listed twice.</summary>
    public IReadOnlyList<ConfigFile> Files => _files;

    /// <param name="path">The main file.</param>
    /// <param name="prefix">The prefix, or null to use the main file's directory.</param>
    public static ConfigDocument Load(string path, string? prefix = null) => Load(path, prefix, ConfigParser.ParseFile);

    /// <summary>Loads through a function, so a change can be checked before it is written.</summary>
    internal static ConfigDocument Load(string path, string? prefix, Func<string, ConfigFile> parse)
    {
        string full = Path.GetFullPath(path);
        var document = new ConfigDocument(Path.GetDirectoryName(full)!, Path.GetFullPath(prefix ?? Path.GetDirectoryName(full)!));
        document.Read(full, parse, depth: 0);
        return document;
    }

    /// <summary>The directives of a list, with each <c>include</c> replaced by the files it names.</summary>
    public IEnumerable<ConfigDirective> Expand(IReadOnlyList<ConfigDirective> directives)
    {
        ArgumentNullException.ThrowIfNull(directives);
        foreach (ConfigDirective directive in directives)
        {
            if (_includes.TryGetValue(directive, out IReadOnlyList<ConfigFile>? files))
            {
                foreach (ConfigDirective inner in files.SelectMany(f => Expand(f.Directives)))
                {
                    yield return inner;
                }
            }
            else
            {
                yield return directive;
            }
        }
    }

    /// <summary>The full path of a configuration, certificate or key file.</summary>
    public string ResolveConfigPath(string path) => Path.GetFullPath(path, Directory);

    /// <summary>The full path of anything else.</summary>
    public string ResolvePath(string path) => Path.GetFullPath(path, Prefix);

    private ConfigFile Read(string path, Func<string, ConfigFile> parse, int depth)
    {
        ConfigFile file = parse(path);
        if (_files.Count == MaxFiles)
        {
            throw new ConfigException(new ConfigLocation(path, 1, 1), $"more than {MaxFiles} configuration files");
        }

        _files.Add(file);
        ReadIncludes(file.Directives, parse, depth);
        return file;
    }

    private void ReadIncludes(IReadOnlyList<ConfigDirective> directives, Func<string, ConfigFile> parse, int depth)
    {
        foreach (ConfigDirective directive in directives)
        {
            if (directive.Block is not null)
            {
                ReadIncludes(directive.Block, parse, depth);
            }
            else if (directive.Name == "include")
            {
                if (directive.Args.Count != 1)
                {
                    throw new ConfigException(directive.Location, "\"include\" needs exactly one path");
                }

                if (depth == MaxIncludeDepth)
                {
                    throw new ConfigException(
                        directive.Location, $"includes are nested deeper than {MaxIncludeDepth} levels; a file may include itself");
                }

                _includes[directive] = [.. FindFiles(directive).Select(path => ReadIncluded(directive, path, parse, depth + 1))];
            }
        }
    }

    private ConfigFile ReadIncluded(ConfigDirective directive, string path, Func<string, ConfigFile> parse, int depth)
    {
        try
        {
            return Read(path, parse, depth);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ConfigException(directive.Location, $"cannot read included file \"{path}\": {e.Message}");
        }
    }

    private IEnumerable<string> FindFiles(ConfigDirective directive)
    {
        string pattern = ResolveConfigPath(directive.Arg(0));
        string name = Path.GetFileName(pattern);
        string directory = Path.GetDirectoryName(pattern) ?? pattern;
        if (directory.AsSpan().ContainsAny('*', '?'))
        {
            throw new ConfigException(directive.Location, "wildcards are allowed only in the file name of an include");
        }

        if (!name.AsSpan().ContainsAny('*', '?'))
        {
            return [pattern];
        }

        if (!System.IO.Directory.Exists(directory))
        {
            return [];
        }

        // Ordinal order gives the same result on every system. Hidden files are skipped, as in nginx.
        return System.IO.Directory.EnumerateFiles(directory)
            .Where(path => !Path.GetFileName(path).StartsWith('.')
                && FileSystemName.MatchesSimpleExpression(name, Path.GetFileName(path), OperatingSystem.IsWindows()))
            .Order(StringComparer.Ordinal);
    }
}
