using System.Text;
using NETWebServer.Configuration;

namespace NETWebServer.Http;

/// <summary>The <c>return</c> directive: a fixed response. It moves to the rewrite project in M2.</summary>
public sealed class ReturnFeature : IHttpFeature
{
    public IReadOnlyList<DirectiveSpec> Directives { get; } =
    [
        new("return", ["server", "location"], 1, 2, c => c.Scope.Get<ReturnSettings>().Handler = ReturnHandler.Parse(c)),
    ];

    public void Inherit(ConfigScope root) => root.Inherit<ReturnSettings>();

    public void AddHandlers(ConfigScope server, ConfigScope location, HandlerSet handlers)
    {
        if (server.Get<ReturnSettings>().Handler is { } forServer)
        {
            handlers.Add(Phase.ServerRewrite, forServer);
        }

        if (location != server && location.Get<ReturnSettings>().Handler is { } forLocation)
        {
            handlers.Add(Phase.Rewrite, forLocation);
        }
    }

    private sealed class ReturnSettings : IConfigSettings
    {
        public ReturnHandler? Handler { get; set; }

        public void InheritFrom(IConfigSettings? outer)
        {
            // Not inherited: a server's "return" already runs for every location in it.
        }
    }
}

/// <summary>Sends one fixed response.</summary>
internal sealed class ReturnHandler : IPhaseHandler
{
    private readonly int _status;
    private readonly byte[]? _location;
    private readonly byte[]? _body;

    private ReturnHandler(int status, byte[]? location, byte[]? body)
    {
        _status = status;
        _location = location;
        _body = body;
    }

    /// <summary>Reads <c>return code [text]</c>, <c>return code url</c> or <c>return url</c>.</summary>
    public static ReturnHandler? Parse(DirectiveContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        string text = context.Arg(context.ArgCount - 1);
        if (context.ArgCount == 1 && IsUrl(text))
        {
            return new ReturnHandler(302, Encoding.UTF8.GetBytes(text), null);
        }

        int status = (int)context.Number(0, 200, 599);
        if (context.ArgCount == 1)
        {
            return new ReturnHandler(status, null, null);
        }

        if (text.Contains('$', StringComparison.Ordinal))
        {
            context.Error(1, "variables in \"return\" are not supported yet");
            return null;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(text);
        if (status is not (301 or 302 or 303 or 307 or 308))
        {
            return new ReturnHandler(status, null, bytes);
        }

        if (!Protocols.Http1.HttpSyntax.IsFieldValue(bytes))
        {
            context.Error(1, "the redirect address contains characters that are not allowed");
            return null;
        }

        return new ReturnHandler(status, bytes, null);
    }

    public ValueTask<PhaseResult> HandleAsync(HttpExchange exchange)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        if (_body is null)
        {
            ErrorPages.Set(exchange, _status);
        }
        else
        {
            exchange.SetResponse(_status, exchange.Location.DefaultType, _body);
        }

        if (_location is not null)
        {
            exchange.AddHeader("Location"u8, _location);
        }

        return new ValueTask<PhaseResult>(PhaseResult.Done);
    }

    private static bool IsUrl(string text) =>
        text.StartsWith("http://", StringComparison.Ordinal) || text.StartsWith("https://", StringComparison.Ordinal);
}
