using System.Globalization;
using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Http.Gateway;

/// <summary>The <c>cors_*</c> directives of one block. They work where <c>cors_allow_origin</c> is set.</summary>
internal sealed class CorsSettings : IConfigSettings
{
    private bool _isOff;

    /// <summary>Which sites may call. An entry with a star allows every name in place of it.</summary>
    public List<(string Start, string? End)> Origins { get; private set; } = [];

    public bool AllowsAll { get; private set; }

    public string? Methods { get; private set; }

    public string? Headers { get; private set; }

    public string? Exposed { get; private set; }

    public bool? Credentials { get; private set; }

    public long? MaxAge { get; private set; }

    public bool IsOn => !_isOff && (AllowsAll || Origins.Count > 0);

    private static CorsSettings Of(DirectiveContext c) => c.Scope.Get<CorsSettings>();

    public static IReadOnlyList<DirectiveSpec> Directives { get; } =
    [
        new("cors_allow_origin", GatewayFeature.All, 1, 100, AddOrigins) { Repeatable = true },
        new("cors_allow_methods", GatewayFeature.All, 1, 20, c => Of(c).Methods = Names(c)),
        new("cors_allow_headers", GatewayFeature.All, 1, 100, c => Of(c).Headers = Names(c)),
        new("cors_expose_headers", GatewayFeature.All, 1, 100, c => Of(c).Exposed = Names(c)),
        new("cors_allow_credentials", GatewayFeature.All, 1, 1, c => Of(c).Credentials = c.Flag(0)),
        new("cors_max_age", GatewayFeature.All, 1, 1, c => Of(c).MaxAge = (long)c.Time(0).TotalSeconds),
    ];

    public void InheritFrom(IConfigSettings? outer)
    {
        var from = (CorsSettings?)outer;
        if (!_isOff && !AllowsAll && Origins.Count == 0 && from is not null)
        {
            (_isOff, AllowsAll, Origins) = (from._isOff, from.AllowsAll, from.Origins);
        }

        Methods ??= from?.Methods ?? "GET, HEAD, POST";
        Headers ??= from?.Headers;
        Exposed ??= from?.Exposed;
        Credentials ??= from?.Credentials ?? false;
        MaxAge ??= from?.MaxAge ?? 600;
    }

    public static void AddOrigins(DirectiveContext context)
    {
        CorsSettings settings = Of(context);
        for (int i = 0; i < context.ArgCount; i++)
        {
            string origin = context.Arg(i);
            if (origin == "off" && context.ArgCount == 1)
            {
                settings._isOff = true;
            }
            else if (origin == "*")
            {
                settings.AllowsAll = true;
            }
            else if (TrySplit(origin, out string start, out string? end))
            {
                settings.Origins.Add((start, end));
            }
            else
            {
                context.Error(i, $"invalid origin \"{origin}\"; it is a scheme and a host without a path, such as \"https://app.example.com\" or \"https://*.example.com\"; \"*\" allows every site");
            }
        }

        if (settings.AllowsAll && settings.Origins.Count > 0)
        {
            context.Error("\"*\" already allows every site; leave out the others");
        }
    }

    /// <summary>Finds whether a site may call.</summary>
    public bool Allows(ReadOnlySpan<byte> origin)
    {
        if (AllowsAll)
        {
            return true;
        }

        foreach ((string start, string? end) in Origins)
        {
            if (end is null)
            {
                if (Ascii.EqualsIgnoreCase(origin, start))
                {
                    return true;
                }
            }
            else if (origin.Length > start.Length + end.Length
                && Ascii.EqualsIgnoreCase(origin[..start.Length], start)
                && Ascii.EqualsIgnoreCase(origin[^end.Length..], end)
                && IsHostName(origin[start.Length..^end.Length]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsHostName(ReadOnlySpan<byte> text)
    {
        foreach (byte c in text)
        {
            if (!char.IsAsciiLetterOrDigit((char)c) && c is not ((byte)'-' or (byte)'.'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TrySplit(string origin, out string start, out string? end)
    {
        (start, end) = (origin, null);
        int scheme = origin.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 1 || !Uri.TryCreate(origin.Replace("*.", "any.", StringComparison.Ordinal), UriKind.Absolute, out Uri? uri)
            || uri.PathAndQuery != "/" || origin.EndsWith('/') || uri.UserInfo.Length > 0 || uri.Fragment.Length > 0)
        {
            return false;
        }

        int star = origin.IndexOf('*', StringComparison.Ordinal);
        if (star < 0)
        {
            return true;
        }

        // Only a whole first part, so that nobody can register a name that fits.
        if (star != scheme + 3 || origin[(star + 1)..] is not ['.', _, ..] || origin.LastIndexOf('*') != star || !origin[(star + 2)..].Contains('.', StringComparison.Ordinal))
        {
            return false;
        }

        (start, end) = (origin[..star], origin[(star + 1)..]);
        return true;
    }

    private static string Names(DirectiveContext context)
    {
        string[] names = [.. Enumerable.Range(0, context.ArgCount).Select(i => context.Arg(i).TrimEnd(','))];
        for (int i = 0; i < names.Length; i++)
        {
            if (!HttpSyntax.IsToken(Encoding.UTF8.GetBytes(names[i])))
            {
                context.Error(i, $"\"{names[i]}\" is not a valid name");
            }
        }

        return string.Join(", ", names);
    }
}

/// <summary>Answers the question that a browser asks before a request from another site.</summary>
internal sealed class CorsHandler : IPhaseHandler
{
    public static bool IsPreflight(HttpExchange exchange) =>
        exchange.Method == HttpMethod.Options
        && exchange.TryGetHeader("origin"u8, out _)
        && exchange.TryGetHeader("access-control-request-method"u8, out _);

    public ValueTask<PhaseResult> HandleAsync(HttpExchange exchange)
    {
        if (exchange.IsSubRequest || !IsPreflight(exchange))
        {
            return new ValueTask<PhaseResult>(PhaseResult.Next);
        }

        // Before the access phase, because browsers send it without any credentials.
        exchange.SetResponse(204, default, default);
        return new ValueTask<PhaseResult>(PhaseResult.Done);
    }
}

/// <summary>Tells browsers which sites may read a response. What another server says about that is replaced.</summary>
internal sealed class CorsFilter(CorsSettings settings) : IHeadFilter
{
    private readonly byte[] _methods = Encoding.ASCII.GetBytes(settings.Methods!);
    private readonly byte[]? _headers = settings.Headers is null ? null : Encoding.ASCII.GetBytes(settings.Headers);
    private readonly byte[]? _exposed = settings.Exposed is null ? null : Encoding.ASCII.GetBytes(settings.Exposed);
    private readonly byte[] _maxAge = Encoding.ASCII.GetBytes(settings.MaxAge!.Value.ToString(CultureInfo.InvariantCulture));

    public void OnHead(HttpExchange exchange)
    {
        exchange.RemoveHeader("Access-Control-Allow-Origin"u8);
        exchange.RemoveHeader("Access-Control-Allow-Credentials"u8);
        exchange.RemoveHeader("Access-Control-Allow-Methods"u8);
        exchange.RemoveHeader("Access-Control-Allow-Headers"u8);
        exchange.RemoveHeader("Access-Control-Expose-Headers"u8);
        exchange.RemoveHeader("Access-Control-Max-Age"u8);
        if (!settings.AllowsAll)
        {
            // Also without this header in the request, or a cache would give the answer to the wrong site.
            exchange.AddHeader("Vary"u8, "Origin"u8);
        }

        if (!exchange.TryGetHeader("origin"u8, out ReadOnlySpan<byte> origin) || !settings.Allows(origin))
        {
            return;
        }

        exchange.AddHeader("Access-Control-Allow-Origin"u8, settings.AllowsAll ? "*"u8 : origin);
        if (settings.Credentials!.Value)
        {
            exchange.AddHeader("Access-Control-Allow-Credentials"u8, "true"u8);
        }

        if (CorsHandler.IsPreflight(exchange))
        {
            exchange.AddHeader("Access-Control-Allow-Methods"u8, _methods);
            if (_headers is not null)
            {
                exchange.AddHeader("Access-Control-Allow-Headers"u8, _headers);
            }

            exchange.AddHeader("Access-Control-Max-Age"u8, _maxAge);
        }
        else if (_exposed is not null)
        {
            exchange.AddHeader("Access-Control-Expose-Headers"u8, _exposed);
        }
    }
}
