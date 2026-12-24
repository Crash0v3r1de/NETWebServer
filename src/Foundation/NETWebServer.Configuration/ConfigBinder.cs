namespace NETWebServer.Configuration;

/// <summary>The outcome of reading a configuration. It can be used only when there are no errors.</summary>
public sealed record ConfigResult(
    ConfigDocument Document, ConfigScope Root, IReadOnlyList<ConfigProblem> Errors, IReadOnlyList<ConfigProblem> Warnings)
{
    public bool Ok => Errors.Count == 0;
}

/// <summary>Matches directives with the table of what the server supports.</summary>
public sealed class ConfigBinder
{
    public const string Main = "main";

    private readonly Dictionary<string, List<DirectiveSpec>> _specs = new(StringComparer.Ordinal);

    public ConfigBinder(IEnumerable<DirectiveSpec> specs)
    {
        ArgumentNullException.ThrowIfNull(specs);
        foreach (DirectiveSpec spec in specs)
        {
            if (!_specs.TryGetValue(spec.Name, out List<DirectiveSpec>? same))
            {
                _specs.Add(spec.Name, same = []);
            }

            // Two features must not claim the same directive in the same block.
            if (same.Any(s => s.Contexts.Intersect(spec.Contexts).Any()))
            {
                throw new ArgumentException($"Directive \"{spec.Name}\" is defined twice for the same block.", nameof(specs));
            }

            same.Add(spec);
        }
    }

    public ConfigResult Bind(ConfigDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var errors = new List<ConfigProblem>();
        var warnings = new List<ConfigProblem>();
        var root = new ConfigScope(Main, null, null);
        BindBlock(document, document.Main.Directives, root, errors, warnings);
        return new ConfigResult(document, root, errors, warnings);
    }

    private void BindBlock(
        ConfigDocument document,
        IReadOnlyList<ConfigDirective> directives,
        ConfigScope scope,
        List<ConfigProblem> errors,
        List<ConfigProblem> warnings)
    {
        foreach (ConfigDirective directive in document.Expand(directives))
        {
            if (Check(directive, scope, out string? problem) is not { } spec)
            {
                errors.Add(new ConfigProblem(directive.Location, problem!));
                continue;
            }

            ConfigScope target = spec.Opens is null ? scope : new ConfigScope(spec.Opens, scope, directive);
            spec.Apply(new DirectiveContext(document, directive, target, errors, warnings));
            if (directive.Block is not null && !spec.HasEntries)
            {
                BindBlock(document, directive.Block, target, errors, warnings);
            }
        }
    }

    private DirectiveSpec? Check(ConfigDirective directive, ConfigScope scope, out string? problem)
    {
        problem = null;
        if (!_specs.TryGetValue(directive.Name, out List<DirectiveSpec>? candidates))
        {
            problem = $"unknown or unsupported directive \"{directive.Name}\"";
            return null;
        }

        DirectiveSpec? spec = candidates.Find(s => s.Contexts.Contains(scope.Context));
        if (spec is null)
        {
            problem = $"\"{directive.Name}\" is not allowed in \"{scope.Context}\"";
        }
        else if ((spec.Opens is not null || spec.HasEntries) && directive.Block is null)
        {
            problem = $"\"{directive.Name}\" needs a block in braces";
        }
        else if (spec.Opens is null && !spec.HasEntries && directive.Block is not null)
        {
            problem = $"\"{directive.Name}\" does not take a block";
        }
        else if (directive.Args.Count < spec.MinArgs || directive.Args.Count > spec.MaxArgs)
        {
            problem = $"wrong number of parameters for \"{directive.Name}\"";
        }
        else if (!spec.Repeatable && !scope.FirstUse(directive, out ConfigDirective earlier))
        {
            problem = $"\"{directive.Name}\" is already set at {earlier.Location}";
        }

        return problem is null ? spec : null;
    }
}
