using NETWebServer.Configuration;
using NETWebServer.Protocols.Jwt;

namespace NETWebServer.Http.Gateway;

/// <summary>What an API gateway needs: who is calling, which sites may call, and copies of requests.</summary>
public sealed class GatewayFeature : IHttpFeature
{
    internal static readonly string[] All = ["http", "server", "location"];

    public IReadOnlyList<DirectiveSpec> Directives { get; } =
    [
        new("auth_basic", All, 1, 1, c => c.Scope.Get<BasicSettings>().Realm = Challenge.Realm(c)),
        new("auth_basic_user_file", All, 1, 1, BasicSettings.LoadUsers),
        new("auth_api_key", All, 1, 2, ApiKeySettings.SetRealm),
        new("auth_api_key_file", All, 1, 1, ApiKeySettings.LoadKeys),
        new("auth_jwt", All, 1, 2, JwtSettings.SetRealm),
        new("auth_jwt_key_file", All, 1, 1, JwtSettings.LoadKeys) { Repeatable = true },
        new("auth_jwt_key_request", All, 1, 1, JwtSettings.SetKeyRequest),
        new("auth_jwt_key_cache", All, 1, 1, JwtSettings.SetKeyCache),
        new("auth_jwt_algorithms", All, 1, 12, JwtSettings.SetAlgorithms),
        new("auth_jwt_issuer", All, 1, 20, c => JwtSettings.AddNames(c, issuer: true)),
        new("auth_jwt_audience", All, 1, 20, c => JwtSettings.AddNames(c, issuer: false)),
        new("auth_jwt_leeway", All, 1, 1, c => c.Scope.Get<JwtSettings>().Leeway = c.Time(0)),
        new("auth_jwt_require_expiry", All, 1, 1, c => c.Scope.Get<JwtSettings>().NeedsExpiry = c.Flag(0)),
        new("auth_jwt_require", All, 1, 20, JwtSettings.AddRequirement) { Repeatable = true },
        new("auth_jwt_claim_set", ["http"], 2, 10, c => JwtSettings.DefineClaim(c, fromHeader: false)) { Repeatable = true },
        new("auth_jwt_header_set", ["http"], 2, 10, c => JwtSettings.DefineClaim(c, fromHeader: true)) { Repeatable = true },
        new("auth_request", All, 1, 1, AuthRequestSettings.SetPath),
        new("auth_request_set", All, 2, 2, AuthRequestSettings.AddVariable) { Repeatable = true },
        new("mirror", All, 1, 1, MirrorSettings.AddPath) { Repeatable = true },
        new("mirror_request_body", All, 1, 1, c => c.Scope.Get<MirrorSettings>().WithBody = c.Flag(0)),
        new("mirror_max_body_size", All, 1, 1, SetMirrorBody),
        new("mirror_max_requests", All, 1, 1, c => c.Scope.Get<MirrorSettings>().MaxRequests = (int)c.Number(0, 1, 10_000)),
        .. CorsSettings.Directives,
    ];

    public void Inherit(ConfigScope root)
    {
        ArgumentNullException.ThrowIfNull(root);
        root.Inherit<BasicSettings>();
        root.Inherit<ApiKeySettings>();
        root.Inherit<JwtSettings>();
        root.Inherit<AuthRequestSettings>();
        root.Inherit<CorsSettings>();
        root.Inherit<MirrorSettings>();
    }

    public void DefineVariables(HttpVariables variables)
    {
        ArgumentNullException.ThrowIfNull(variables);
        variables.Define("api_key_name", static (e, ref w) => Append(Verified.Of(e).KeyName.Span, ref w));
        variables.Define("jwt_payload", static (e, ref w) => Verified.Of(e).Token is { } token && Append(token.Payload.Span, ref w));
        variables.DefineFamily("jwt_claim_", static name => Claim(name, fromHeader: false), isVerified: true);
        variables.DefineFamily("jwt_header_", static name => Claim(name, fromHeader: true), isVerified: true);
        variables.MarkVerified("api_key_name");
        variables.MarkVerified("jwt_payload");
    }

    public void Check(ConfigScope root, List<ConfigProblem> errors)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(errors);
        foreach (ConfigScope scope in root.Children.Where(c => c.Context == "http").SelectMany(h => h.Children).Where(s => s.Context == "server"))
        {
            CheckBlock(scope, errors);
        }
    }

    public void AddHandlers(ConfigScope server, ConfigScope location, HandlerSet handlers)
    {
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(handlers);
        CorsSettings cors = location.Get<CorsSettings>();
        if (cors.IsOn)
        {
            handlers.Add(Phase.PreAccess, new CorsHandler());
            handlers.AddFilter(FilterOrder.Headers, new CorsFilter(cors));
        }

        BasicSettings basic = location.Get<BasicSettings>();
        if (!string.IsNullOrEmpty(basic.Realm))
        {
            var rule = new BasicRule(basic);
            handlers.AddRule(rule);
            handlers.Attach(rule);
        }

        ApiKeySettings keys = location.Get<ApiKeySettings>();
        if (!string.IsNullOrEmpty(keys.Realm))
        {
            handlers.AddRule(new ApiKeyRule(keys));
        }

        JwtSettings jwt = location.Get<JwtSettings>();
        if (!string.IsNullOrEmpty(jwt.Realm))
        {
            handlers.AddRule(new JwtRule(jwt));
        }

        AuthRequestSettings request = location.Get<AuthRequestSettings>();
        if (!string.IsNullOrEmpty(request.Path))
        {
            handlers.AddRule(new AuthRequestRule(request));
        }

        MirrorSettings mirror = location.Get<MirrorSettings>();
        if (mirror.Paths.Count > 0)
        {
            handlers.Add(Phase.PreContent, new MirrorHandler(mirror));
        }
    }

    private static void CheckBlock(ConfigScope scope, List<ConfigProblem> errors)
    {
        ConfigLocation place = scope.Directive!.Location;
        if (!string.IsNullOrEmpty(scope.Get<BasicSettings>().Realm) && scope.Get<BasicSettings>().Users is null)
        {
            errors.Add(new ConfigProblem(place, "\"auth_basic\" needs \"auth_basic_user_file\""));
        }

        if (!string.IsNullOrEmpty(scope.Get<ApiKeySettings>().Realm) && scope.Get<ApiKeySettings>().Names is null)
        {
            errors.Add(new ConfigProblem(place, "\"auth_api_key\" needs \"auth_api_key_file\""));
        }

        JwtSettings jwt = scope.Get<JwtSettings>();
        if (!string.IsNullOrEmpty(jwt.Realm))
        {
            if (jwt.Keys.Count == 0 && jwt.Remote is null)
            {
                errors.Add(new ConfigProblem(place, "\"auth_jwt\" needs \"auth_jwt_key_file\" or \"auth_jwt_key_request\""));
            }
            else if (jwt.Keys.Find(k => (k.Algorithms & jwt.Algorithms) == JwtAlgorithms.Empty) is { } unused)
            {
                errors.Add(new ConfigProblem(place, $"the keys for tokens fit only {unused.Algorithms}, but \"auth_jwt_algorithms\" does not allow that; algorithms with a secret must be named there"));
            }
        }

        CorsSettings cors = scope.Get<CorsSettings>();
        if (cors is { IsOn: true, AllowsAll: true, Credentials: true })
        {
            errors.Add(new ConfigProblem(place, "\"cors_allow_credentials\" with \"cors_allow_origin *\" would let every site act for the user; name the sites"));
        }

        foreach (ConfigScope location in scope.Children.Where(c => c.Context == "location"))
        {
            CheckBlock(location, errors);
        }
    }

    private static void SetMirrorBody(DirectiveContext context)
    {
        long size = context.Size(0);
        if (size is < 1 or > 16 * 1024 * 1024)
        {
            context.Error(0, "\"mirror_max_body_size\" must be from 1 to 16m, because the body is kept in memory");
        }

        context.Scope.Get<MirrorSettings>().MaxBodyBytes = size;
    }

    private static VariableGetter Claim(string name, bool fromHeader)
    {
        string[] path = [name];
        return (e, ref w) => Verified.Of(e).Token is { } token && (fromHeader ? token.WriteHeader(path, ref w) : token.WriteClaim(path, ref w));
    }

    private static bool Append(ReadOnlySpan<byte> value, ref Core.ByteWriter writer)
    {
        writer.Append(value);
        return !value.IsEmpty;
    }
}
