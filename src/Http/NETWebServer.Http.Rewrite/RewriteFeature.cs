using NETWebServer.Configuration;

namespace NETWebServer.Http.Rewrite;

/// <summary>Everything that changes a request's address, or answers it directly.</summary>
public sealed class RewriteFeature : IHttpFeature
{
    private const string If = "if";

    private static readonly string[] Blocks = ["server", "location", If];

    public IReadOnlyList<DirectiveSpec> Directives { get; } =
    [
        new("return", Blocks, 1, 2, c => Add(c, ReturnStep.Parse(c))) { Repeatable = true },
        new("rewrite", Blocks, 2, 3, c => Add(c, RewriteStep.Parse(c))) { Repeatable = true },
        new("set", Blocks, 2, 2, c => Add(c, SetStep.Parse(c))) { Repeatable = true },
        new("break", Blocks, 0, 0, c => Add(c, new BreakStep())) { Repeatable = true },
        new(If, ["server", "location"], 1, 64, AddIf) { Opens = If, Repeatable = true },
        new("map", ["http"], 2, 2, MapDirective.Apply) { HasEntries = true, Repeatable = true },
        new("geo", ["http"], 1, 2, GeoDirective.Apply) { HasEntries = true, Repeatable = true },
        new("split_clients", ["http"], 2, 2, SplitClientsDirective.Apply) { HasEntries = true, Repeatable = true },
    ];

    public void Inherit(ConfigScope root) => root.Inherit<RewriteSettings>();

    public void AddServerHandlers(ConfigScope server, HandlerSet handlers)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(handlers);
        if (server.Get<RewriteSettings>().Steps is { Count: > 0 } steps)
        {
            handlers.Add(Phase.ServerRewrite, new RewriteHandler(steps, inLocation: false));
        }
    }

    public void AddHandlers(ConfigScope server, ConfigScope location, HandlerSet handlers)
    {
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(handlers);
        if (location != server && location.Get<RewriteSettings>().Steps is { Count: > 0 } steps)
        {
            handlers.Add(Phase.Rewrite, new RewriteHandler(steps, inLocation: true));
        }
    }

    private static void Add(DirectiveContext context, IRewriteStep? step)
    {
        if (step is not null)
        {
            context.Scope.Get<RewriteSettings>().Steps.Add(step);
        }
    }

    private static void AddIf(DirectiveContext context)
    {
        // The block's own steps are added to the same list when its directives are read.
        if (Condition.Parse(context) is { } condition)
        {
            context.Scope.Outer!.Get<RewriteSettings>().Steps.Add(new IfStep(condition, context.Scope.Get<RewriteSettings>().Steps));
        }
    }

    private sealed class RewriteSettings : IConfigSettings
    {
        // Not inherited: the server's steps already run for every location in it.
        public List<IRewriteStep> Steps { get; } = [];

        public void InheritFrom(IConfigSettings? outer)
        {
        }
    }
}

internal enum StepResult
{
    Next,

    /// <summary>Leave the remaining steps out.</summary>
    Stop,

    /// <summary>The answer is set.</summary>
    Done,
}

/// <summary>What one request has gone through in one block.</summary>
internal ref struct RewriteState
{
    /// <summary>Whether the path changed, so that the location must be chosen again.</summary>
    public bool Changed;
}

internal interface IRewriteStep
{
    StepResult Run(HttpExchange exchange, ref RewriteState state);
}

/// <summary>Runs the steps of one block in the order they were written.</summary>
internal sealed class RewriteHandler(List<IRewriteStep> steps, bool inLocation) : IPhaseHandler
{
    private readonly IRewriteStep[] _steps = [.. steps];

    public ValueTask<PhaseResult> HandleAsync(HttpExchange exchange)
    {
        var state = new RewriteState();
        foreach (IRewriteStep step in _steps)
        {
            StepResult result = step.Run(exchange, ref state);
            if (result == StepResult.Done)
            {
                return new ValueTask<PhaseResult>(PhaseResult.Done);
            }

            if (result == StepResult.Stop)
            {
                break;
            }
        }

        // After a server's steps the location is chosen anyway.
        return new ValueTask<PhaseResult>(state.Changed && inLocation ? PhaseResult.FindLocation : PhaseResult.Next);
    }
}
