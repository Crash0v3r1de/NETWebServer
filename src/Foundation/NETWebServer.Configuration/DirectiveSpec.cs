namespace NETWebServer.Configuration;

/// <summary>Settings for one block. Every settings type is created for every block.</summary>
public interface IConfigSettings
{
    /// <summary>
    /// Fills in everything this block did not set, from the block around it. The outermost block
    /// gets null and must fill in defaults.
    /// </summary>
    void InheritFrom(IConfigSettings? outer);
}

/// <summary>One block of the configuration, such as a <c>server</c>, with its settings.</summary>
public sealed class ConfigScope
{
    private readonly Dictionary<Type, IConfigSettings> _settings = [];
    private readonly Dictionary<string, ConfigDirective> _seen = [];
    private readonly List<ConfigScope> _children = [];

    internal ConfigScope(string context, ConfigScope? outer, ConfigDirective? directive)
    {
        Context = context;
        Outer = outer;
        Directive = directive;
        outer?._children.Add(this);
    }

    /// <summary>The block's name: <c>main</c>, <c>http</c>, <c>server</c> and so on.</summary>
    public string Context { get; }

    public ConfigScope? Outer { get; }

    /// <summary>The directive that opened the block, or null for the whole file.</summary>
    public ConfigDirective? Directive { get; }

    public IReadOnlyList<ConfigScope> Children => _children;

    /// <summary>The block's own settings of one type, created on first use.</summary>
    public T Get<T>()
        where T : class, IConfigSettings, new()
    {
        if (!_settings.TryGetValue(typeof(T), out IConfigSettings? settings))
        {
            settings = new T();
            _settings.Add(typeof(T), settings);
        }

        return (T)settings;
    }

    /// <summary>Applies inheritance for one settings type to this block and everything inside it.</summary>
    public void Inherit<T>()
        where T : class, IConfigSettings, new()
    {
        T own = Get<T>();
        own.InheritFrom(Outer?.Get<T>());
        foreach (ConfigScope child in _children)
        {
            child.Inherit<T>();
        }
    }

    internal bool FirstUse(ConfigDirective directive, out ConfigDirective earlier)
    {
        if (_seen.TryGetValue(directive.Name, out earlier!))
        {
            return false;
        }

        _seen.Add(directive.Name, directive);
        return true;
    }
}

/// <summary>What a directive's code can use while the configuration is read.</summary>
public sealed class DirectiveContext
{
    private readonly List<ConfigProblem> _errors;
    private readonly List<ConfigProblem> _warnings;

    internal DirectiveContext(
        ConfigDocument document, ConfigDirective directive, ConfigScope scope, List<ConfigProblem> errors, List<ConfigProblem> warnings)
    {
        Document = document;
        Directive = directive;
        Scope = scope;
        _errors = errors;
        _warnings = warnings;
    }

    public ConfigDocument Document { get; }

    public ConfigDirective Directive { get; }

    /// <summary>For a block directive this is the new block; otherwise the block it is written in.</summary>
    public ConfigScope Scope { get; }

    public int ArgCount => Directive.Args.Count;

    /// <summary>The lines in the directive's own block, with included files in place.</summary>
    public IEnumerable<ConfigDirective> Entries => Document.Expand(Directive.Block ?? []);

    /// <summary>Reports a problem with one line of the block.</summary>
    public void Error(ConfigDirective entry, string message)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _errors.Add(new ConfigProblem(entry.Location, message));
    }

    public string Arg(int index) => Directive.Arg(index);

    public void Error(string message) => _errors.Add(new ConfigProblem(Directive.Location, message));

    public void Error(int arg, string message) => _errors.Add(new ConfigProblem(Directive.Args[arg].Location, message));

    public void Warn(string message) => _warnings.Add(new ConfigProblem(Directive.Location, message));

    public long Size(int arg, long min = 0, long max = long.MaxValue) =>
        Checked(arg, ConfigValue.TryParseSize(Arg(arg), out long value), value, min, max, "size");

    public long Number(int arg, long min = 0, long max = long.MaxValue) =>
        Checked(arg, ConfigValue.TryParseDigits(Arg(arg), out long value), value, min, max, "number");

    public TimeSpan Time(int arg)
    {
        if (ConfigValue.TryParseTime(Arg(arg), out TimeSpan value) && value <= TimeSpan.FromDays(365))
        {
            return value;
        }

        Error(arg, $"\"{Directive.Name}\" has an invalid time \"{Arg(arg)}\"");
        return TimeSpan.FromSeconds(1);
    }

    public bool Flag(int arg)
    {
        if (Arg(arg) is "on")
        {
            return true;
        }

        if (Arg(arg) is not "off")
        {
            Error(arg, $"\"{Directive.Name}\" must be \"on\" or \"off\", not \"{Arg(arg)}\"");
        }

        return false;
    }

    private long Checked(int arg, bool parsed, long value, long min, long max, string kind)
    {
        if (!parsed)
        {
            Error(arg, $"\"{Directive.Name}\" has an invalid {kind} \"{Arg(arg)}\"");
            return min;
        }

        if (value < min || value > max)
        {
            Error(arg, $"\"{Directive.Name}\" must be between {min} and {max}, not \"{Arg(arg)}\"");
            return min;
        }

        return value;
    }
}

/// <summary>Describes one directive: where it is allowed, what it takes and what it does.</summary>
/// <param name="Name">The directive's name.</param>
/// <param name="Contexts">The blocks it may be written in.</param>
/// <param name="MinArgs">Fewest parameters allowed.</param>
/// <param name="MaxArgs">Most parameters allowed.</param>
/// <param name="Apply">Checks the parameters and stores them in the block's settings.</param>
public sealed record DirectiveSpec(string Name, string[] Contexts, int MinArgs, int MaxArgs, Action<DirectiveContext> Apply)
{
    /// <summary>The context the directive opens, or null if it ends with a semicolon.</summary>
    public string? Opens { get; init; }

    /// <summary>
    /// Whether the block holds data in directive syntax, as <c>map</c> and <c>types</c> do. The
    /// directive reads it itself with <see cref="DirectiveContext.Entries"/>.
    /// </summary>
    public bool HasEntries { get; init; }

    /// <summary>Whether it may appear more than once in the same block.</summary>
    public bool Repeatable { get; init; }

    /// <summary>
    /// An nginx directive that tunes something this server does by itself. It is accepted, so that
    /// existing files work, and a warning says that it changes nothing. Never use this for a
    /// directive whose absence would change an answer, a limit or who has access.
    /// </summary>
    public static DirectiveSpec NotNeeded(string name, string[] contexts, bool flag = false) =>
        new(name, contexts, 1, flag ? 1 : 64, c =>
        {
            if (flag)
            {
                _ = c.Flag(0);
            }

            c.Warn($"\"{name}\" is not needed and changes nothing; the server takes care of this by itself");
        });
}
