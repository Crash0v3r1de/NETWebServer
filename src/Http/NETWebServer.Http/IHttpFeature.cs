using NETWebServer.Configuration;

namespace NETWebServer.Http;

/// <summary>What one feature adds to the web server. Each feature project has one class that implements it.</summary>
public interface IHttpFeature
{
    IReadOnlyList<DirectiveSpec> Directives { get; }

    /// <summary>Applies inheritance to the feature's own settings.</summary>
    void Inherit(ConfigScope root);

    /// <summary>Called before <see cref="Inherit"/> with the files, for defaults that depend on where they are.</summary>
    void UseDocument(ConfigDocument document, ConfigScope root)
    {
    }

    /// <summary>Adds variables that the feature computes.</summary>
    void DefineVariables(HttpVariables variables)
    {
    }

    /// <summary>Reports problems that can be seen only when every directive is known.</summary>
    void Check(ConfigScope root, List<ConfigProblem> errors)
    {
    }

    /// <summary>Adds handlers that run for every request to a server, before its location is chosen.</summary>
    void AddServerHandlers(ConfigScope server, HandlerSet handlers)
    {
    }

    /// <summary>Adds the feature's handlers and filters for one location.</summary>
    /// <param name="server">The server the location is in.</param>
    /// <param name="location">The location, or the server itself for requests that match no location.</param>
    /// <param name="handlers">Receives the handlers.</param>
    void AddHandlers(ConfigScope server, ConfigScope location, HandlerSet handlers);
}

/// <summary>Collects handlers by phase and turns them into the flat list that runs for each request.</summary>
public sealed class HandlerSet
{
    private readonly List<(Phase Phase, IPhaseHandler Handler)> _handlers = [];
    private readonly List<(FilterOrder Order, IHeadFilter Filter)> _filters = [];
    private readonly List<object> _attached = [];
    private readonly List<IAccessRule> _rules = [];

    public void Add(Phase phase, IPhaseHandler handler)
    {
        if (phase is Phase.FindLocation or Phase.Access or Phase.Log)
        {
            throw new ArgumentException($"The {phase} phase belongs to the server itself, or has rules.", nameof(phase));
        }

        _handlers.Add((phase, handler));
    }

    /// <summary>Adds a rule to the access phase. Rules are asked in the order they were added.</summary>
    public void AddRule(IAccessRule rule) => _rules.Add(rule);

    /// <summary>Settings that variables need later. They are found with <see cref="LocationSettings.Find{T}"/>.</summary>
    public void Attach(object settings) => _attached.Add(settings);

    internal object[] AttachedToArray() => [.. _attached];

    public void AddFilter(FilterOrder order, IHeadFilter filter) => _filters.Add((order, filter));

    internal IHeadFilter[] FiltersToArray() => [.. _filters.OrderBy(f => f.Order).Select(f => f.Filter)];

    // OrderBy is stable, so handlers in one phase keep their order.
    public IPhaseHandler[] ToArray(bool anyRule = false) =>
        [.. (_rules.Count == 0 ? _handlers : _handlers.Append((Phase: Phase.Access, Handler: new AccessHandler([.. _rules], anyRule))))
            .OrderBy(h => h.Phase).Select(h => h.Handler)];
}
