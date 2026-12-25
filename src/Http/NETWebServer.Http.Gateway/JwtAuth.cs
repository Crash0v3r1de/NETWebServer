using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Core;
using NETWebServer.Protocols.Http1;
using NETWebServer.Protocols.Jwt;

namespace NETWebServer.Http.Gateway;

/// <summary>One <c>auth_jwt_require</c>.</summary>
internal sealed record JwtRequirement(ValueTemplate[] Values, int Status);

/// <summary>The <c>auth_jwt*</c> directives of one block.</summary>
internal sealed class JwtSettings : IConfigSettings
{
    private long? _cacheMs;
    private string? _keyPath;

    /// <summary>Empty for "off".</summary>
    public string? Realm { get; private set; }

    /// <summary>Where the token is, or null for the Authorization header.</summary>
    public ValueTemplate? Source { get; private set; }

    public List<JwtKeySet> Keys { get; private set; } = [];

    public KeySource? Remote { get; private set; }

    public JwtAlgorithms Algorithms { get; private set; }

    public List<string> Issuers { get; private set; } = [];

    public List<string> Audiences { get; private set; } = [];

    public TimeSpan? Leeway { get; set; }

    public bool? NeedsExpiry { get; set; }

    public List<JwtRequirement> Requirements { get; private set; } = [];

    public void InheritFrom(IConfigSettings? outer)
    {
        var from = (JwtSettings?)outer;
        Source = Realm is null ? from?.Source : Source;
        Realm ??= from?.Realm;
        bool ownKeys = Keys.Count > 0 || _keyPath is not null;
        Keys = ownKeys || from is null ? Keys : from.Keys;
        bool sameSource = _cacheMs is null || _cacheMs == from?._cacheMs;
        _cacheMs ??= from?._cacheMs ?? 10 * 60 * 1000;
        if (!ownKeys)
        {
            _keyPath = from?._keyPath;
        }

        // Blocks that inherit the source share its keys.
        Remote = _keyPath is null ? null : !ownKeys && sameSource ? from!.Remote : new KeySource(_keyPath, _cacheMs.Value);
        Algorithms = Algorithms != JwtAlgorithms.Empty ? Algorithms : from?.Algorithms ?? JwtAlgorithms.PublicKey;
        Issuers = Issuers.Count > 0 || from is null ? Issuers : from.Issuers;
        Audiences = Audiences.Count > 0 || from is null ? Audiences : from.Audiences;
        Leeway ??= from?.Leeway ?? TimeSpan.Zero;
        NeedsExpiry ??= from?.NeedsExpiry ?? true;
        Requirements = Requirements.Count > 0 || from is null ? Requirements : from.Requirements;
    }

    private static JwtSettings Of(DirectiveContext c) => c.Scope.Get<JwtSettings>();

    public static void SetRealm(DirectiveContext context)
    {
        Of(context).Realm = Challenge.Realm(context);
        if (context.ArgCount == 2)
        {
            if (!context.Arg(1).StartsWith("token=$", StringComparison.Ordinal))
            {
                context.Error(1, "the second parameter must be \"token=\" and a variable, for example \"token=$cookie_session\"");
                return;
            }

            Of(context).Source = ValueTemplate.Compile(context.Arg(1)[6..], context, 1);
        }
    }

    public static void LoadKeys(DirectiveContext context)
    {
        string path = context.Document.ResolveConfigPath(context.Arg(0));
        try
        {
            if (JwtKeySet.Parse(File.ReadAllBytes(path), out string? problem) is { } keys)
            {
                Of(context).Keys.Add(keys);
                return;
            }

            context.Error(0, $"the key set \"{path}\" cannot be used: {problem}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            context.Error(0, $"cannot read \"{path}\": {e.Message}");
        }
    }

    public static void SetKeyRequest(DirectiveContext context)
    {
        if (!context.Arg(0).StartsWith('/'))
        {
            context.Error(0, "\"auth_jwt_key_request\" needs the path of a location that answers with the keys; that location can use \"proxy_pass\"");
        }

        Of(context)._keyPath = context.Arg(0);
    }

    public static void SetKeyCache(DirectiveContext context)
    {
        TimeSpan time = context.Time(0);
        if (time < TimeSpan.FromSeconds(10) || time > TimeSpan.FromDays(7))
        {
            context.Error(0, "\"auth_jwt_key_cache\" must be from 10s to 7d");
        }

        Of(context)._cacheMs = (long)time.TotalMilliseconds;
    }

    public static void SetAlgorithms(DirectiveContext context)
    {
        for (int i = 0; i < context.ArgCount; i++)
        {
            JwtAlgorithms algorithm = JwtAlgorithmNames.Find(context.Arg(i));
            if (algorithm == JwtAlgorithms.Empty)
            {
                context.Error(i, $"unknown algorithm \"{context.Arg(i)}\"; use RS256, PS256, ES256 or HS256, or the same with 384 or 512");
            }

            Of(context).Algorithms |= algorithm;
        }

        if ((Of(context).Algorithms & JwtAlgorithms.Secret) != 0 && (Of(context).Algorithms & JwtAlgorithms.PublicKey) != 0)
        {
            context.Error("algorithms with a secret (HS256, HS384, HS512) and with a public key cannot be allowed in the same block");
        }
    }

    public static void AddNames(DirectiveContext context, bool issuer)
    {
        for (int i = 0; i < context.ArgCount; i++)
        {
            (issuer ? Of(context).Issuers : Of(context).Audiences).Add(context.Arg(i));
        }
    }

    public static void AddRequirement(DirectiveContext context)
    {
        int status = 401;
        int count = context.ArgCount;
        if (context.Arg(count - 1) is "error=401" or "error=403")
        {
            status = context.Arg(count - 1) == "error=403" ? 403 : 401;
            count--;
        }

        ValueTemplate?[] values = [.. Enumerable.Range(0, count).Select(i => ValueTemplate.Compile(context, i))];
        if (count == 0 || values.Any(v => v is null or { IsConstant: true }))
        {
            context.Error("\"auth_jwt_require\" needs variables, and perhaps \"error=401\" or \"error=403\" at the end");
            return;
        }

        Of(context).Requirements.Add(new JwtRequirement(values!, status));
    }

    /// <summary><c>auth_jwt_claim_set $variable name ...</c></summary>
    public static void DefineClaim(DirectiveContext context, bool fromHeader)
    {
        if (HttpVariables.NameIn(context, 0) is not { } name)
        {
            return;
        }

        string[] path = [.. Enumerable.Range(1, context.ArgCount - 1).Select(context.Arg)];
        HttpVariables variables = HttpVariables.Of(context.Scope);
        if (!variables.Define(name, (e, ref w) => Verified.Of(e).Token is { } token && (fromHeader ? token.WriteHeader(path, ref w) : token.WriteClaim(path, ref w))))
        {
            context.Error(0, $"variable \"${name}\" already exists");
        }

        variables.MarkVerified(name);
    }
}

internal sealed class JwtRule(JwtSettings settings) : IAccessRule
{
    private static readonly string[] Subject = ["sub"];

    private readonly byte[] _missing = Encoding.ASCII.GetBytes($"Bearer realm=\"{settings.Realm}\"");
    private readonly byte[] _wrong = Encoding.ASCII.GetBytes($"Bearer realm=\"{settings.Realm}\", error=\"invalid_token\"");
    private readonly JwtRules _rules = new()
    {
        Issuers = settings.Issuers,
        Audiences = settings.Audiences,
        Leeway = settings.Leeway!.Value,
        NeedsExpiry = settings.NeedsExpiry!.Value,
    };

    public async ValueTask<AccessResult> CheckAsync(HttpExchange exchange)
    {
        JwtToken? token = Read(exchange, out bool isMissing, out string? problem);
        if (isMissing)
        {
            Challenge.LogMissing(exchange, "token");
            return Challenge.Deny(exchange, _missing);
        }

        if (token is not null)
        {
            if (await VerifyAsync(exchange, token).ConfigureAwait(false) is not { } signature)
            {
                // Nobody can say whether the token is good. The error log has the reason.
                ErrorPages.Set(exchange, 500);
                return AccessResult.Denied;
            }

            problem = signature switch
            {
                JwtSignature.Valid => token.CheckClaims(_rules, DateTimeOffset.UtcNow),
                JwtSignature.NotAllowed => $"its algorithm \"{token.AlgorithmName}\" is not allowed",
                JwtSignature.UnknownKey => "its key is not known",
                _ => "its signature is wrong",
            };
        }

        if (problem is not null)
        {
            Challenge.LogDenied(exchange, $"sent a token that is not accepted: {problem}");
            return Challenge.Deny(exchange, _wrong);
        }

        object? before = exchange.Credentials;
        exchange.Credentials = Verified.Of(exchange) with { Token = token };
        foreach (JwtRequirement requirement in settings.Requirements)
        {
            if (requirement.Values.Any(v => v.Evaluate(exchange).Span is [] or [(byte)'0']))
            {
                Challenge.LogDenied(exchange, "sent a token without something that \"auth_jwt_require\" asks for");
                exchange.Credentials = before;
                if (requirement.Status == 401)
                {
                    return Challenge.Deny(exchange, _wrong);
                }

                ErrorPages.Set(exchange, requirement.Status);
                return AccessResult.Denied;
            }
        }

        SetUser(exchange, token!);
        return AccessResult.Allowed;
    }

    private static void SetUser(HttpExchange exchange, JwtToken token)
    {
        byte[] buffer = new byte[256];
        var writer = new ByteWriter(buffer);
        if (token.WriteClaim(Subject, ref writer) && !writer.Truncated)
        {
            exchange.User = buffer.AsMemory(0, writer.Length);
        }
    }

    private JwtToken? Read(HttpExchange exchange, out bool isMissing, out string? problem)
    {
        ReadOnlySpan<byte> text = default;
        if (settings.Source is { } source)
        {
            text = source.Evaluate(exchange).Span;
        }
        else if (exchange.TryGetHeader(KnownHeader.Authorization, out ReadOnlySpan<byte> value) && value.Length > 7 && Ascii.EqualsIgnoreCase(value[..7], "bearer "u8))
        {
            text = HttpSyntax.TrimWhitespace(value[7..]);
        }

        problem = null;
        isMissing = text.IsEmpty;
        return isMissing ? null : JwtToken.Parse(text, out problem);
    }

    /// <summary>Checks the signature with all keys. Null means that the keys cannot be fetched.</summary>
    private async ValueTask<JwtSignature?> VerifyAsync(HttpExchange exchange, JwtToken token)
    {
        JwtSignature result = JwtSignature.UnknownKey;
        foreach (JwtKeySet keys in settings.Keys)
        {
            result = Better(result, token.CheckSignature(keys, settings.Algorithms));
        }

        if (settings.Remote is { } remote && result is not (JwtSignature.Valid or JwtSignature.NotAllowed))
        {
            JwtKeySet? keys = await remote.GetAsync(exchange, null).ConfigureAwait(false);
            if (keys is null)
            {
                return result == JwtSignature.UnknownKey ? null : result;
            }

            result = Better(result, token.CheckSignature(keys, settings.Algorithms));

            // The issuer may have a new key. Without a name in the token that looks like a wrong signature.
            if (result == JwtSignature.UnknownKey || (result == JwtSignature.Invalid && token.KeyId is null))
            {
                if (await remote.GetAsync(exchange, keys).ConfigureAwait(false) is { } newer)
                {
                    result = token.CheckSignature(newer, settings.Algorithms);
                }
            }
        }

        return result;
    }

    private static JwtSignature Better(JwtSignature a, JwtSignature b) =>
        a == JwtSignature.Valid || b == JwtSignature.UnknownKey ? a : b;
}
