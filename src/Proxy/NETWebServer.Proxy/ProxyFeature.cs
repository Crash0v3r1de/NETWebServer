using NETWebServer.Configuration;
using NETWebServer.Http;

namespace NETWebServer.Proxy;

/// <summary>Passes requests to other servers: <c>proxy_pass</c>, <c>upstream</c> and what belongs to them.</summary>
public sealed class ProxyFeature : IHttpFeature
{
    public IReadOnlyList<DirectiveSpec> Directives { get; } = [.. ProxyConfig.Directives, .. UpstreamConfig.Directives, .. ResolverConfig.Directives];

    public void UseDocument(ConfigDocument document, ConfigScope root)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(root);
        root.Get<ProxyConfig>().UseDefaultBodyFolder(document.ResolvePath(Path.Combine("temp", "client_body")));
    }

    public void Inherit(ConfigScope root)
    {
        ArgumentNullException.ThrowIfNull(root);
        root.Inherit<ResolverConfig>();
        root.Inherit<ProxyConfig>();
    }

    public void DefineVariables(HttpVariables variables) => ProxyVariables.Define(variables);

    public void Check(ConfigScope root, List<ConfigProblem> errors)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(errors);
        foreach (ConfigScope http in root.Children.Where(s => s.Context == "http"))
        {
            // The groups are known first, because a location may come before the group it uses.
            var upstreams = new UpstreamSet();
            foreach (ConfigScope block in http.Children.Where(s => s.Context == "upstream"))
            {
                UpstreamConfig config = block.Get<UpstreamConfig>();
                config.Check(block, errors);
                ConfigDirective directive = block.Directive!;
                var group = new GroupUse(config.Build(directive.Arg(0), block.Get<ResolverConfig>().Resolver));
                if (!upstreams.TryAdd(group))
                {
                    errors.Add(new ConfigProblem(directive.Location, $"upstream \"{directive.Arg(0)}\" exists already"));
                }
            }

            foreach (ConfigScope server in http.Children.Where(s => s.Context == "server"))
            {
                Build(server, upstreams, errors);
            }

            if (errors.Count > 0)
            {
                upstreams.Dispose();
            }
        }
    }

    public void AddHandlers(ConfigScope server, ConfigScope location, HandlerSet handlers)
    {
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(handlers);
        if (location.Get<ProxyConfig>().Built is { } settings)
        {
            handlers.Add(Phase.Content, new ProxyHandler(settings));
            handlers.Attach(settings.Upstreams);
        }
    }

    private static void Build(ConfigScope scope, UpstreamSet upstreams, List<ConfigProblem> errors)
    {
        scope.Get<ProxyConfig>().Build(scope, upstreams, errors);
        foreach (ConfigScope location in scope.Children.Where(s => s.Context == "location"))
        {
            Build(location, upstreams, errors);
        }
    }
}
