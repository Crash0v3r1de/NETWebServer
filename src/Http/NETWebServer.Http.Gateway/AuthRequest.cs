using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Logging;

namespace NETWebServer.Http.Gateway;

/// <summary><c>auth_request</c> and <c>auth_request_set</c>.</summary>
internal sealed class AuthRequestSettings : IConfigSettings
{
    /// <summary>Empty for "off".</summary>
    public string? Path { get; private set; }

    public List<(int Variable, ValueTemplate Value)> Variables { get; private set; } = [];

    public void InheritFrom(IConfigSettings? outer)
    {
        var from = (AuthRequestSettings?)outer;
        Path ??= from?.Path;
        Variables = Variables.Count > 0 || from is null ? Variables : from.Variables;
    }

    public static void SetPath(DirectiveContext context)
    {
        string path = context.Arg(0);
        if (path != "off" && !path.StartsWith('/'))
        {
            context.Error(0, "\"auth_request\" needs the path of a location, or \"off\"");
        }

        context.Scope.Get<AuthRequestSettings>().Path = path == "off" ? "" : path;
    }

    public static void AddVariable(DirectiveContext context)
    {
        if (HttpVariables.NameIn(context, 0) is not { } name || ValueTemplate.Compile(context, 1) is not { } value)
        {
            return;
        }

        HttpVariables variables = HttpVariables.Of(context.Scope);
        if (variables.Declare(name) is not { } index)
        {
            context.Error(0, $"variable \"${name}\" cannot be changed");
            return;
        }

        variables.MarkVerified(name);
        context.Scope.Get<AuthRequestSettings>().Variables.Add((index, value));
    }
}

/// <summary>Asks a location whether a request may go on: 2xx allows it, 401 and 403 refuse it.</summary>
internal sealed class AuthRequestRule(AuthRequestSettings settings) : IAccessRule
{
    private readonly byte[] _path = Encoding.UTF8.GetBytes(settings.Path!);
    private readonly (int Variable, ValueTemplate Value)[] _variables = [.. settings.Variables];

    public async ValueTask<AccessResult> CheckAsync(HttpExchange exchange)
    {
        using var question = new SubRequest(exchange, SubRequestKind.Question, _path, default);
        bool complete = await question.RunAsync().ConfigureAwait(false);
        int status = complete ? question.Status : 0;
        if (complete)
        {
            foreach ((int variable, ValueTemplate value) in _variables)
            {
                exchange.SetVariable(variable, value.Evaluate(question).Span);
            }
        }

        switch (status)
        {
            case >= 200 and < 300:
                return AccessResult.Allowed;
            case 401:
                ErrorPages.Set(exchange, 401);
                if (question.TryGetResponseHeader("WWW-Authenticate"u8, out ReadOnlySpan<byte> challenge))
                {
                    exchange.AddHeader("WWW-Authenticate"u8, challenge);
                }

                return AccessResult.Denied;
            case 403:
                ErrorPages.Set(exchange, 403);
                return AccessResult.Denied;
            default:
                // Without an answer nobody gets in.
                exchange.Services.Log.Write(LogLevel.Error, LogEvent.AuthorityUnavailable,
                    $"\"auth_request {settings.Path}\" got {(complete ? $"the unexpected status {status}" : "no complete answer")}, client {exchange.Client}");
                ErrorPages.Set(exchange, 500);
                return AccessResult.Denied;
        }
    }
}
