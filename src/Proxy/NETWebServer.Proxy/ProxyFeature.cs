using NETWebServer.Configuration;
using NETWebServer.Http;
using NETWebServer.Php.Contracts;

namespace NETWebServer.Proxy;

/// <summary>Passes requests to other servers: <c>proxy_pass</c>, <c>grpc_pass</c>, <c>fastcgi_pass</c>,
/// <c>uwsgi_pass</c>, <c>scgi_pass</c>, <c>memcached_pass</c>, <c>upstream</c>, <c>php_pool</c> and what belongs to them.</summary>
public sealed class ProxyFeature : IHttpFeature
{
    public IReadOnlyList<DirectiveSpec> Directives { get; } = [.. ProxyConfig.Directives, .. GrpcConfig.Directives, .. AppConfig.AppDirectives, .. PhpPoolSettings.Directives, .. UpstreamConfig.Directives, .. HealthMatch.Directives, .. ResolverConfig.Directives];

    public void UseDocument(ConfigDocument document, ConfigScope root)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(root);
        root.Get<ProxyConfig>().UseDefaultBodyFolder(document.ResolvePath(Path.Combine("temp", "client_body")));
        root.Get<PhpPools>().Document = document;
    }

    public void Inherit(ConfigScope root)
    {
        ArgumentNullException.ThrowIfNull(root);
        root.Inherit<ResolverConfig>();
        root.Inherit<ProxyConfig>();
        root.Inherit<GrpcConfig>();
        root.Inherit<FastCgiConfig>();
        root.Inherit<UwsgiConfig>();
        root.Inherit<ScgiConfig>();
        root.Inherit<MemcachedConfig>();
    }

    public void DefineVariables(HttpVariables variables)
    {
        ProxyVariables.Define(variables);
        AppVariables.Define(variables);
    }

    public void Check(ConfigScope root, List<ConfigProblem> errors)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(errors);
        PhpPools pools = root.Get<PhpPools>();
        pools.AddKeys(root.Get<KeyFiles>().Paths);
        pools.Check(root, errors);
        foreach (ConfigScope http in root.Children.Where(s => s.Context == "http"))
        {
            // The groups are known first, because a location may come before the group it uses.
            var upstreams = new UpstreamSet();
            var caches = new CacheSet();
            foreach (ConfigScope block in http.Children.Where(s => s.Context == "upstream"))
            {
                UpstreamConfig config = block.Get<UpstreamConfig>();
                config.Check(block, errors);
                ConfigDirective directive = block.Directive!;
                var group = new GroupUse(config.Build(directive.Arg(0), block, upstreams, errors), config.Key, config.Sticky);
                if (!upstreams.TryAdd(group))
                {
                    errors.Add(new ConfigProblem(directive.Location, $"upstream \"{directive.Arg(0)}\" exists already"));
                }
            }

            foreach (PhpPool pool in pools.All)
            {
                if (PhpPools.ToGroup(pool, errors) is { } group)
                {
                    upstreams.Add(pool, group);
                }
            }

            foreach (ConfigScope server in http.Children.Where(s => s.Context == "server"))
            {
                Build(server, upstreams, caches, errors);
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
        foreach (ProxyConfig config in Protocols(location))
        {
            if (config.Built is { } settings)
            {
                handlers.Add(Phase.Content, new ProxyHandler(settings));
                handlers.Attach(settings.Upstreams);
                handlers.Attach(settings.Caches);
                if (settings.App is not null)
                {
                    handlers.Attach(settings.App);
                }
            }
        }
    }

    private static void Build(ConfigScope scope, UpstreamSet upstreams, CacheSet caches, List<ConfigProblem> errors)
    {
        ProxyConfig[] used = [.. Protocols(scope).Where(p => p.Pass is not null)];
        if (used.Length > 1)
        {
            errors.Add(new ConfigProblem(used[1].Pass!.Location, $"\"{used[1].Pass!.Name}\" and \"{used[0].Pass!.Name}\" cannot both be in one location"));
        }

        foreach (ProxyConfig config in used)
        {
            config.Build(scope, upstreams, caches, errors);
        }

        foreach (ConfigScope location in scope.Children.Where(s => s.Context == "location"))
        {
            Build(location, upstreams, caches, errors);
        }
    }

    private static IEnumerable<ProxyConfig> Protocols(ConfigScope scope) =>
        [scope.Get<ProxyConfig>(), scope.Get<GrpcConfig>(), scope.Get<FastCgiConfig>(), scope.Get<UwsgiConfig>(), scope.Get<ScgiConfig>(), scope.Get<MemcachedConfig>()];
}
