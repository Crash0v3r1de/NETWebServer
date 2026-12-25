using System.Globalization;
using NETWebServer.Configuration;
using NETWebServer.Core;
using NETWebServer.Logging;
using NETWebServer.Store;

namespace NETWebServer.Http.Access;

/// <summary>How long a quota lasts. Periods begin at the same moment for everybody, in UTC.</summary>
internal enum QuotaPeriod
{
    Minute,
    Hour,
    Day,
    Month,
}

internal static class QuotaPeriods
{
    /// <summary>The number of the period a moment is in, and the seconds until the next one.</summary>
    public static (long Number, long SecondsLeft) At(QuotaPeriod period, DateTime utc)
    {
        if (period == QuotaPeriod.Month)
        {
            DateTime next = new DateTime(utc.Year, utc.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1);
            return ((utc.Year * 12L) + utc.Month, (long)Math.Ceiling((next - utc).TotalSeconds));
        }

        long length = period switch { QuotaPeriod.Minute => 60, QuotaPeriod.Hour => 3600, _ => 86400 };
        long seconds = utc.Ticks / TimeSpan.TicksPerSecond;
        return (seconds / length, length - (seconds % length));
    }
}

/// <summary>One <c>quota</c>.</summary>
internal sealed class Quota(ValueTemplate limit)
{
    private const string Unlimited = "unlimited";

    public ZoneUse Zone { get; set; } = null!;

    public QuotaPeriod Period => (QuotaPeriod)Zone.Rate;

    /// <summary>The limit for a request, or null if it has none.</summary>
    /// <exception cref="HttpFailure">The value is not a number. Guessing would lift the limit.</exception>
    public long? LimitOf(HttpExchange exchange)
    {
        Span<byte> buffer = stackalloc byte[32];
        var writer = new ByteWriter(buffer);
        limit.Write(exchange, ref writer);
        if (!writer.Truncated && TryParse(writer.Written, out long? result))
        {
            return result;
        }

        throw new HttpFailure(500, $"the limit of the quota in zone \"{Zone.Name}\" is not a number or \"{Unlimited}\"");
    }

    public static bool TryParse(ReadOnlySpan<byte> text, out long? result)
    {
        result = null;
        if (System.Text.Ascii.Equals(text, Unlimited))
        {
            return true;
        }

        bool valid = long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long number);
        result = number;
        return valid;
    }
}

internal sealed class QuotaSettings : IConfigSettings
{
    public List<Quota> Quotas { get; private set; } = [];

    public int? Status { get; set; }

    public bool? SendsHeaders { get; set; }

    public void InheritFrom(IConfigSettings? outer)
    {
        var from = (QuotaSettings?)outer;
        Quotas = Quotas.Count > 0 || from is null ? Quotas : from.Quotas;
        Status ??= from?.Status ?? 429;
        SendsHeaders ??= from?.SendsHeaders ?? true;
    }

    public static void AddZone(DirectiveContext context)
    {
        string text = context.Arg(2);
        if (!text.StartsWith("period=", StringComparison.Ordinal) || text[7..] is not ("minute" or "hour" or "day" or "month"))
        {
            context.Error(2, $"invalid period \"{text}\"; use \"period=minute\", \"hour\", \"day\" or \"month\"");
            return;
        }

        // The period is part of the name: counters of a day mean nothing for a month.
        LimitDirectives.AddZone(context, ZoneKind.Quota, (long)Enum.Parse<QuotaPeriod>(text[7..], ignoreCase: true), text + " ");
    }

    public static void Add(DirectiveContext context)
    {
        string? zone = null;
        ValueTemplate? limit = null;
        for (int i = 0; i < context.ArgCount; i++)
        {
            string option = context.Arg(i);
            if (option.StartsWith("zone=", StringComparison.Ordinal))
            {
                zone = option[5..];
            }
            else if (option.StartsWith("limit=", StringComparison.Ordinal))
            {
                limit = ValueTemplate.Compile(option[6..], context, i);
                if (limit is { IsConstant: true } && !Quota.TryParse(limit.Constant.Span, out _))
                {
                    context.Error(i, $"invalid limit \"{option[6..]}\"; use a number, a variable or \"unlimited\"");
                }
            }
            else
            {
                context.Error(i, $"invalid \"quota\" parameter \"{option}\"");
            }
        }

        if (zone is null || limit is null)
        {
            context.Error("\"quota\" needs \"zone=\" and \"limit=\"");
            return;
        }

        var quota = new Quota(limit);
        context.Scope.Get<QuotaSettings>().Quotas.Add(quota);
        LimitZones.Of(context.Scope).Refer(zone, ZoneKind.Quota, context.Directive.Location, z => quota.Zone = z);
    }
}

/// <summary>Counts a request against the quotas of one location.</summary>
internal sealed class QuotaHandler(QuotaSettings settings) : IPhaseHandler
{
    private readonly Quota[] _quotas = [.. settings.Quotas];
    private readonly int _status = settings.Status!.Value;

    public ValueTask<PhaseResult> HandleAsync(HttpExchange exchange)
    {
        if (exchange.Steps.HasFlag(RequestSteps.Quota))
        {
            return new ValueTask<PhaseResult>(PhaseResult.Next);
        }

        exchange.Steps |= RequestSteps.Quota;
        DateTime now = DateTime.UtcNow;
        QuotaState least = default;
        for (int i = 0; i < _quotas.Length; i++)
        {
            Quota quota = _quotas[i];
            if (quota.LimitOf(exchange) is not { } limit || !quota.Zone.TryGetKey(exchange, out UInt128 key))
            {
                continue;
            }

            (long period, long left) = QuotaPeriods.At(quota.Period, now);
            if (!quota.Zone.Zone.TryCount(key, period, limit, out long used))
            {
                Uncount(exchange, i, now);
                return new ValueTask<PhaseResult>(Reject(exchange, quota, new QuotaState(Math.Max(limit, 1), 0, left)));
            }

            if (least.Limit == 0 || limit - used < least.Remaining)
            {
                least = new QuotaState(limit, limit - used, left);
            }
        }

        exchange.Quota = least;
        return new ValueTask<PhaseResult>(PhaseResult.Next);
    }

    /// <summary>A request that one quota refuses does not count for the others.</summary>
    private void Uncount(HttpExchange exchange, int count, DateTime now)
    {
        foreach (Quota quota in _quotas.AsSpan(0, count))
        {
            if (quota.LimitOf(exchange) is not null && quota.Zone.TryGetKey(exchange, out UInt128 key))
            {
                quota.Zone.Zone.Uncount(key, QuotaPeriods.At(quota.Period, now).Number);
            }
        }
    }

    private PhaseResult Reject(HttpExchange exchange, Quota quota, QuotaState state)
    {
        ErrorLog log = exchange.Services.Log;
        if (log.IsEnabled(LogLevel.Warning))
        {
            log.Write(LogLevel.Warning, LogEvent.RequestLimited, $"client {exchange.Client.ToIPAddress()} has used up the quota of zone \"{quota.Zone.Name}\"");
        }

        exchange.Quota = state;
        ErrorPages.Set(exchange, _status);
        return PhaseResult.Done;
    }
}

/// <summary>Tells clients how much is left.</summary>
internal sealed class QuotaFilter : IHeadFilter
{
    public void OnHead(HttpExchange exchange)
    {
        QuotaState quota = exchange.Quota;
        if (quota.Limit == 0)
        {
            return;
        }

        Add(exchange, "RateLimit-Limit"u8, quota.Limit);
        Add(exchange, "RateLimit-Remaining"u8, quota.Remaining);
        Add(exchange, "RateLimit-Reset"u8, quota.ResetSeconds);
        if (quota.Remaining == 0 && exchange.Status is 429 or 503)
        {
            Add(exchange, "Retry-After"u8, quota.ResetSeconds);
        }
    }

    private static void Add(HttpExchange exchange, ReadOnlySpan<byte> name, long value)
    {
        Span<byte> text = stackalloc byte[20];
        value.TryFormat(text, out int length, provider: CultureInfo.InvariantCulture);
        exchange.RemoveHeader(name);
        exchange.AddHeader(name, text[..length]);
    }
}
