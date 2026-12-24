using NETWebServer.Configuration;

namespace NETWebServer.Server;

/// <summary>Everything the server contains, listed by hand. Nothing is discovered at run time.</summary>
internal static class Features
{
    public static IEnumerable<DirectiveSpec> Directives =>
    [
        .. MainSettings.Directives,
    ];
}
