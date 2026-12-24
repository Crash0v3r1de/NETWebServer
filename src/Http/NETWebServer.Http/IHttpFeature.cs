using NETWebServer.Configuration;

namespace NETWebServer.Http;

/// <summary>What one feature adds to the web server. Each feature project has one class that implements it.</summary>
public interface IHttpFeature
{
    IReadOnlyList<DirectiveSpec> Directives { get; }

    /// <summary>Applies inheritance to the feature's own settings.</summary>
    void Inherit(ConfigScope root);

    /// <summary>Adds the feature's handlers for one location.</summary>
    /// <param name="server">The server the location is in.</param>
    /// <param name="location">The location, or the server itself for requests that match no location.</param>
    /// <param name="handlers">Receives the handlers.</param>
    void AddHandlers(ConfigScope server, ConfigScope location, HandlerSet handlers);
}

/// <summary>Collects handlers by phase and turns them into the flat list that runs for each request.</summary>
public sealed class HandlerSet
{
    private readonly List<(Phase Phase, IPhaseHandler Handler)> _handlers = [];

    public void Add(Phase phase, IPhaseHandler handler)
    {
        if (phase is Phase.FindLocation or Phase.Log)
        {
            throw new ArgumentException($"The {phase} phase belongs to the server itself.", nameof(phase));
        }

        _handlers.Add((phase, handler));
    }

    // OrderBy is stable, so handlers in one phase keep their order.
    public IPhaseHandler[] ToArray() => [.. _handlers.OrderBy(h => h.Phase).Select(h => h.Handler)];
}
