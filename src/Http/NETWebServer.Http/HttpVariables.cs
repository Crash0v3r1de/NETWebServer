using NETWebServer.Configuration;

namespace NETWebServer.Http;

/// <summary>
/// The variables of one <c>http</c> block: the built-in ones and those that directives such as
/// <c>set</c> and <c>map</c> add. A variable may be used before the directive that defines it.
/// </summary>
public sealed class HttpVariables : IConfigSettings
{
    private readonly Dictionary<string, Entry> _entries = [];
    private readonly List<(string Prefix, Func<string, VariableGetter> Create, bool IsVerified)> _families = [];

    // Known only after the access phase, by themselves or because they are made from such variables.
    private readonly HashSet<string> _verified = ["remote_user"];
    private readonly Dictionary<string, IEnumerable<string>> _sources = [];

    /// <summary>How many variables a request must have room for.</summary>
    public int Count { get; private set; }

    public static HttpVariables Of(ConfigScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        while (scope.Context != "http" && scope.Outer is not null)
        {
            scope = scope.Outer;
        }

        return scope.Get<HttpVariables>();
    }

    public void InheritFrom(IConfigSettings? outer)
    {
    }

    /// <summary>Uses a variable. If nothing defines it by the end, <see cref="Check"/> reports it.</summary>
    /// <param name="name">The name without its dollar sign. Case does not matter.</param>
    /// <param name="location">Where it is used.</param>
    /// <param name="isPath">Whether the value is part of the decoded path, and so needs escaping in a URL.</param>
    public VariableGetter Reference(string name, ConfigLocation location, out bool isPath)
    {
        ArgumentNullException.ThrowIfNull(name);
        name = name.ToLowerInvariant();
        isPath = name is "uri" or "document_uri";
        if (name.Length == 1 && name[0] is >= '1' and <= '9')
        {
            isPath = true;
            int index = name[0] - '1';
            return (e, ref w) => e.WriteCapture(index, ref w);
        }

        if (!_entries.TryGetValue(name, out Entry? entry))
        {
            if (Variables.Find(name) is { } builtIn)
            {
                return builtIn;
            }

            entry = new Entry(location);
            _entries.Add(name, entry);
        }

        return (e, ref w) => entry.Getter!(e, ref w);
    }

    /// <summary>
    /// Makes a variable that <see cref="HttpExchange.SetVariable"/> can change, and returns its
    /// number. Returns null for the name of a built-in variable or one that is computed.
    /// </summary>
    public int? Declare(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        name = name.ToLowerInvariant();
        if (!IsName(name) || (Variables.Find(name) is not null && !_entries.ContainsKey(name)))
        {
            return null;
        }

        if (!_entries.TryGetValue(name, out Entry? entry))
        {
            entry = new Entry(default);
            _entries.Add(name, entry);
        }

        if (entry.Getter is null)
        {
            int index = Count++;
            entry.Index = index;
            entry.Getter = (e, ref w) => e.WriteVariable(index, ref w);
        }

        return entry.Index;
    }

    /// <summary>Marks a variable whose value comes from the access phase, such as who the user is.</summary>
    public void MarkVerified(string name) => _verified.Add(name.ToLowerInvariant());

    /// <summary>Says from which others a variable is made.</summary>
    public void MarkSources(string name, IEnumerable<ValueTemplate?> templates) =>
        _sources[name.ToLowerInvariant()] = [.. templates.SelectMany(t => t?.VariableNames ?? []).Distinct()];

    /// <summary>
    /// Whether a value is known only after the access phase. A limit with such a key must come
    /// later, because an empty key is not limited.
    /// </summary>
    public bool IsVerified(ValueTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        var open = new Stack<string>(template.VariableNames);
        var seen = new HashSet<string>();
        while (open.TryPop(out string? name))
        {
            if (!seen.Add(name))
            {
                continue;
            }

            if (_verified.Contains(name) || _families.Exists(f => f.IsVerified && name.StartsWith(f.Prefix, StringComparison.Ordinal)))
            {
                return true;
            }

            foreach (string source in _sources.GetValueOrDefault(name) ?? [])
            {
                open.Push(source);
            }
        }

        return false;
    }

    /// <summary>Adds a variable that is computed when it is used. Returns false if the name is taken.</summary>
    public bool Define(string name, VariableGetter getter)
    {
        ArgumentNullException.ThrowIfNull(name);
        name = name.ToLowerInvariant();
        if (!IsName(name) || Variables.Find(name) is not null)
        {
            return false;
        }

        if (!_entries.TryGetValue(name, out Entry? entry))
        {
            entry = new Entry(default);
            _entries.Add(name, entry);
        }

        if (entry.Getter is not null)
        {
            return false;
        }

        // Two maps may use each other. Without a limit that would end the process.
        entry.Getter = (e, ref w) =>
        {
            if (!e.EnterVariable())
            {
                throw new HttpFailure(500, $"variable \"${name}\" is defined by itself");
            }

            try
            {
                return getter(e, ref w);
            }
            finally
            {
                e.LeaveVariable();
            }
        };
        return true;
    }

    /// <summary>Adds every variable whose name starts with a prefix, such as <c>upstream_http_</c>.</summary>
    /// <param name="prefix">The start of the names, in lower case.</param>
    /// <param name="create">Makes the variable for the rest of the name. It is called only for names that are used.</param>
    /// <param name="isVerified">See <see cref="MarkVerified"/>.</param>
    public void DefineFamily(string prefix, Func<string, VariableGetter> create, bool isVerified = false) => _families.Add((prefix, create, isVerified));

    /// <summary>Whether the configuration uses a variable whose name starts like this. Known once all directives are read.</summary>
    public bool UsesFamily(string prefix) => _entries.Keys.Any(name => name.StartsWith(prefix, StringComparison.Ordinal));

    /// <summary>Reads the name in a parameter such as <c>$name</c>. Reports an error and returns null if there is none.</summary>
    public static string? NameIn(DirectiveContext context, int arg)
    {
        ArgumentNullException.ThrowIfNull(context);
        string text = context.Arg(arg);
        if (text.StartsWith('$') && IsName(text[1..]))
        {
            return text[1..];
        }

        context.Error(arg, $"invalid variable name \"{text}\"");
        return null;
    }

    /// <summary>Declares a variable for each named group.</summary>
    public int[] DeclareGroups(ByteRegex regex, Action<string> error)
    {
        ArgumentNullException.ThrowIfNull(regex);
        ArgumentNullException.ThrowIfNull(error);
        return [.. regex.GroupNames.Select(name =>
        {
            int? slot = Declare(name);
            if (slot is null)
            {
                error($"\"{name}\" cannot be used as a group name, because the variable already exists");
            }

            return slot ?? 0;
        })];
    }

    internal void Check(List<ConfigProblem> errors)
    {
        foreach ((string name, Entry entry) in _entries.Where(e => e.Value.Getter is null))
        {
            (string? prefix, Func<string, VariableGetter>? create, _) = _families.Find(f => name.Length > f.Prefix.Length && name.StartsWith(f.Prefix, StringComparison.Ordinal));
            if (create is not null)
            {
                entry.Getter = create(name[prefix!.Length..]);
                continue;
            }

            errors.Add(new ConfigProblem(entry.FirstUse, $"unknown variable \"${name}\""));
        }
    }

    private static bool IsName(string name) =>
        name.Length > 0 && !char.IsAsciiDigit(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    private sealed class Entry(ConfigLocation firstUse)
    {
        public ConfigLocation FirstUse { get; } = firstUse;

        public VariableGetter? Getter { get; set; }

        public int? Index { get; set; }
    }
}
