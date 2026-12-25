namespace NETWebServer.Http;

/// <summary>nginx's request phases, in order. Handlers in one phase run in the order they were added.</summary>
public enum Phase
{
    PostRead,
    ServerRewrite,
    FindLocation,
    Rewrite,
    PostRewrite,
    PreAccess,
    Access,
    PostAccess,
    PreContent,
    Content,
    Log,
}

public enum PhaseResult
{
    /// <summary>Go on with the next handler.</summary>
    Next,

    /// <summary>The response is set or was already sent. Skip to the log phase.</summary>
    Done,

    /// <summary>The path has changed or a named location was chosen. Pick the location again and go on there.</summary>
    FindLocation,

    /// <summary>An internal redirect. Start again with the server's own handlers.</summary>
    Restart,

    /// <summary>Used by the pipeline itself: the location is chosen and its handlers come next.</summary>
    EnterLocation,
}

/// <summary>Knows the content type that belongs to the name in a request.</summary>
public interface IContentTypes
{
    ReadOnlyMemory<byte> TypeOf(HttpExchange exchange);
}

/// <summary>
/// One step in handling a request. A handler serves many requests at the same time, so it keeps
/// no state about any of them. It should complete synchronously when it does no I/O.
/// </summary>
public interface IPhaseHandler
{
    ValueTask<PhaseResult> HandleAsync(HttpExchange exchange);
}
