using System.Net;
using NETWebServer.Configuration;

namespace NETWebServer.Http.Metrics;

/// <summary>The directive <c>metrics</c>, which answers with the server's numbers in the text format of Prometheus.</summary>
public sealed class MetricsFeature : IHttpFeature
{
    private const string Remote = "remote";

    public IReadOnlyList<DirectiveSpec> Directives { get; } = [new("metrics", ["location"], 0, 1, SetMetrics)];

    public void Inherit(ConfigScope root)
    {
        // Like proxy_pass, it belongs to one location only.
    }

    public void AddHandlers(ConfigScope server, ConfigScope location, HandlerSet handlers)
    {
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(handlers);
        MetricsSettings settings = location.Get<MetricsSettings>();
        if (settings.Enabled)
        {
            var handler = new MetricsHandler(settings.Remote);
            handlers.Attach(handler);
            handlers.Add(Phase.Content, handler);
        }
    }

    private static void SetMetrics(DirectiveContext c)
    {
        MetricsSettings settings = c.Scope.Get<MetricsSettings>();
        settings.Enabled = true;
        if (c.ArgCount == 1)
        {
            settings.Remote = c.Arg(0) == Remote;
            if (!settings.Remote)
            {
                c.Error(0, $"invalid parameter \"{c.Arg(0)}\"; only \"{Remote}\" is known");
            }
        }
    }
}

internal sealed class MetricsSettings : IConfigSettings
{
    public bool Enabled { get; set; }

    /// <summary>Whether clients on other computers may read the numbers too, as far as the access rules let them.</summary>
    public bool Remote { get; set; }

    public void InheritFrom(IConfigSettings? outer)
    {
    }
}

internal sealed class MetricsHandler(bool remote) : IPhaseHandler, IServerResource
{
    private static readonly byte[] MediaType = "text/plain; version=0.0.4; charset=utf-8"u8.ToArray();

    private ServerMetrics? _metrics;

    public void Activate(HttpServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _metrics = services.Metrics;
    }

    public void Dispose()
    {
    }

    public ValueTask<PhaseResult> HandleAsync(HttpExchange exchange)
    {
        if (exchange.Method is not (Protocols.Http1.HttpMethod.Get or Protocols.Http1.HttpMethod.Head))
        {
            throw new HttpFailure(405, "metrics can only be read");
        }

        // How busy the server is helps an attacker, so other computers are allowed only on purpose.
        if (!remote && !(IPAddress.IsLoopback(exchange.Client.ToIPAddress()) && IPAddress.IsLoopback(exchange.Peer.ToIPAddress())))
        {
            throw new HttpFailure(403, "metrics are for this computer only; \"metrics remote\" changes that");
        }

        exchange.AddHeader("Cache-Control"u8, "no-store"u8);
        exchange.SetResponse(200, MediaType, _metrics!.Write());
        return new ValueTask<PhaseResult>(PhaseResult.Done);
    }
}
