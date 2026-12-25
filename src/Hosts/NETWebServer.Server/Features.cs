using NETWebServer.Configuration;
using NETWebServer.Http;
using NETWebServer.Http.Access;
using NETWebServer.Http.Compression;
using NETWebServer.Http.Gateway;
using NETWebServer.Http.Metrics;
using NETWebServer.Http.Rewrite;
using NETWebServer.Http.StaticFiles;
using NETWebServer.Proxy;
using NETWebServer.StreamProxy;

namespace NETWebServer.Server;

/// <summary>Everything the server contains, listed by hand. Nothing is discovered at run time.</summary>
internal static class Features
{
    public static IReadOnlyList<IHttpFeature> Http { get; } =
    [
        new RewriteFeature(),
        new AccessFeature(),

        // After the limits, so that they also protect the slow checks.
        new GatewayFeature(),
        new CompressionFeature(),
        new MetricsFeature(),
        new ProxyFeature(),

        // Last, because it answers whatever no other feature has answered.
        new StaticFilesFeature(),
    ];

    public static IEnumerable<DirectiveSpec> Directives =>
    [
        .. MainSettings.Directives,
        .. HttpCoreSettings.Directives,
        .. Http.SelectMany(f => f.Directives),
        .. StreamConfig.Directives,
    ];
}
