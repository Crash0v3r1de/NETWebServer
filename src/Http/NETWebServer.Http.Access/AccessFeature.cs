using NETWebServer.Configuration;
using NETWebServer.Core;

namespace NETWebServer.Http.Access;

/// <summary>Address rules, limits and response headers.</summary>
public sealed class AccessFeature : IHttpFeature
{
    private static readonly string[] All = ["http", "server", "location"];

    public IReadOnlyList<DirectiveSpec> Directives { get; } =
    [
        new("allow", All, 1, 1, c => AddressRules.Add(c, allow: true)) { Repeatable = true },
        new("deny", All, 1, 1, c => AddressRules.Add(c, allow: false)) { Repeatable = true },
        new("limit_req_zone", ["http"], 3, 3, LimitDirectives.AddRateZone) { Repeatable = true },
        new("limit_conn_zone", ["http"], 2, 2, LimitDirectives.AddConnectionZone) { Repeatable = true },
        new("limit_req", All, 1, 3, LimitDirectives.AddRate) { Repeatable = true },
        new("limit_conn", All, 2, 2, LimitDirectives.AddConnections) { Repeatable = true },
        new("quota_zone", ["http"], 3, 3, QuotaSettings.AddZone) { Repeatable = true },
        new("quota", All, 2, 2, QuotaSettings.Add) { Repeatable = true },
        new("quota_status", All, 1, 1, c => c.Scope.Get<QuotaSettings>().Status = (int)c.Number(0, 400, 599)),
        new("quota_headers", All, 1, 1, c => c.Scope.Get<QuotaSettings>().SendsHeaders = c.Flag(0)),
        new("limit_req_status", All, 1, 1, c => Limits(c).RateStatus = (int)c.Number(0, 400, 599)),
        new("limit_conn_status", All, 1, 1, c => Limits(c).ConnectionStatus = (int)c.Number(0, 400, 599)),
        new("limit_req_log_level", All, 1, 1, c => Limits(c).RateLevel = LimitDirectives.Level(c)),
        new("limit_conn_log_level", All, 1, 1, c => Limits(c).ConnectionLevel = LimitDirectives.Level(c)),
        new("limit_req_dry_run", All, 1, 1, c => Limits(c).RateDryRun = c.Flag(0)),
        new("limit_conn_dry_run", All, 1, 1, c => Limits(c).ConnectionDryRun = c.Flag(0)),
        new("add_header", All, 2, 3, HeaderSettings.Add) { Repeatable = true },
        new("add_header_inherit", All, 1, 1, HeaderSettings.SetInheritance),
        new("expires", All, 1, 2, HeaderSettings.SetExpires),
    ];

    public void Inherit(ConfigScope root)
    {
        ArgumentNullException.ThrowIfNull(root);
        root.Inherit<AddressRules>();
        root.Inherit<LimitZones>();
        root.Inherit<LimitSettings>();
        root.Inherit<QuotaSettings>();
        root.Inherit<HeaderSettings>();
    }

    public void DefineVariables(HttpVariables variables)
    {
        ArgumentNullException.ThrowIfNull(variables);
        variables.Define("limit_req_status", static (e, ref w) => Status(e.RateLimit, ref w));
        variables.Define("limit_conn_status", static (e, ref w) => Status(e.ConnectionLimit, ref w));
    }

    public void Check(ConfigScope root, List<ConfigProblem> errors)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(errors);
        foreach (ConfigScope http in root.Children.Where(c => c.Context == "http"))
        {
            http.Get<LimitZones>().Check(errors);
        }
    }

    public void AddHandlers(ConfigScope server, ConfigScope location, HandlerSet handlers)
    {
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(handlers);
        LimitSettings limits = location.Get<LimitSettings>();
        if (limits.Rates.Count > 0)
        {
            foreach (IGrouping<bool, RateLimit> group in limits.Rates.GroupBy(r => IsLate(location, r.Zone)))
            {
                handlers.Add(group.Key ? Phase.PostAccess : Phase.PreAccess, new RateLimitHandler(limits, group, group.Key));
            }

            limits.Rates.ForEach(r => handlers.Attach(r.Zone));
        }

        if (limits.Connections.Count > 0)
        {
            foreach (IGrouping<bool, ConnectionLimit> group in limits.Connections.GroupBy(r => IsLate(location, r.Zone)))
            {
                handlers.Add(group.Key ? Phase.PostAccess : Phase.PreAccess, new ConnectionLimitHandler(limits, group, group.Key));
            }

            limits.Connections.ForEach(c => handlers.Attach(c.Zone));
        }

        AddressRules rules = location.Get<AddressRules>();
        if (rules.Rules.Count > 0)
        {
            handlers.AddRule(new AddressHandler(rules));
        }

        QuotaSettings quotas = location.Get<QuotaSettings>();
        if (quotas.Quotas.Count > 0)
        {
            // Always after the access phase, so that a refused request costs nobody anything.
            handlers.Add(Phase.PostAccess, new QuotaHandler(quotas));
            quotas.Quotas.ForEach(q => handlers.Attach(q.Zone));
            if (quotas.SendsHeaders!.Value)
            {
                handlers.AddFilter(FilterOrder.Headers, new QuotaFilter());
            }
        }

        HeaderSettings headers = location.Get<HeaderSettings>();
        if (headers.Headers.Count > 0 || headers.Expires is not null)
        {
            handlers.AddFilter(FilterOrder.Headers, new HeaderFilter(headers));
        }
    }

    /// <summary>A key made from who the user is would be empty before the access phase, and an empty key is not limited.</summary>
    private static bool IsLate(ConfigScope scope, ZoneUse zone) => HttpVariables.Of(scope).IsVerified(zone.Key);

    private static LimitSettings Limits(DirectiveContext c) => c.Scope.Get<LimitSettings>();

    private static bool Status(LimitStatus status, ref ByteWriter writer)
    {
        writer.Append(status switch
        {
            LimitStatus.Passed => "PASSED"u8,
            LimitStatus.Delayed => "DELAYED"u8,
            LimitStatus.Rejected => "REJECTED"u8,
            LimitStatus.DelayedDryRun => "DELAYED_DRY_RUN"u8,
            LimitStatus.RejectedDryRun => "REJECTED_DRY_RUN"u8,
            _ => default,
        });
        return status != LimitStatus.None;
    }
}
