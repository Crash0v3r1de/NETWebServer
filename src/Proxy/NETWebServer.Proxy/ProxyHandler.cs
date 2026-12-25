using NETWebServer.Http;

namespace NETWebServer.Proxy;

/// <summary>Answers every request of a location with the response of another server.</summary>
internal sealed class ProxyHandler(ProxySettings settings) : IPhaseHandler
{
    public ValueTask<PhaseResult> HandleAsync(HttpExchange exchange) =>
        ProxyRequest.Of(exchange, settings.Upstreams.Requests).RunAsync(settings);
}
