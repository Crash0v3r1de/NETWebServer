using NETWebServer.Configuration;
using NETWebServer.Http;

namespace NETWebServer.Server;

/// <summary>Everything the server contains, listed by hand. Nothing is discovered at run time.</summary>
internal static class Features
{
    public static IReadOnlyList<IHttpFeature> Http { get; } =
    [
        new ReturnFeature(),
    ];

    public static IEnumerable<DirectiveSpec> Directives =>
    [
        .. MainSettings.Directives,
        .. HttpCoreSettings.Directives,
        .. Http.SelectMany(f => f.Directives),
    ];
}
