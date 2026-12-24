using System.Buffers;
using System.Buffers.Text;
using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Core;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Http.Access;

/// <summary>One <c>add_header</c>.</summary>
internal sealed record AddedHeader(byte[] Name, ValueTemplate Value, bool Always);

/// <summary>What <c>expires</c> says, before it is applied to a response.</summary>
/// <param name="Kind">How the time is given.</param>
/// <param name="Seconds">A distance from now or from the last change, or a time of day.</param>
internal readonly record struct Expiry(ExpiryKind Kind, long Seconds);

internal enum ExpiryKind
{
    Off,
    FromNow,
    FromModification,
    TimeOfDay,
    Never,
    Max,
}

internal sealed class HeaderSettings : IConfigSettings
{
    private string _inheritance = "on";

    public List<AddedHeader> Headers { get; private set; } = [];

    /// <summary>Null means that nothing is added.</summary>
    public ValueTemplate? Expires { get; private set; }

    /// <summary>Whether <c>expires</c> counts from the last change.</summary>
    public bool FromModification { get; private set; }

    public static void Add(DirectiveContext context)
    {
        byte[] name = Encoding.UTF8.GetBytes(context.Arg(0));
        if (!HttpSyntax.IsToken(name))
        {
            context.Error(0, $"\"{context.Arg(0)}\" is not a header name");
            return;
        }

        if (context.Arg(0).ToLowerInvariant() is "content-length" or "transfer-encoding" or "connection" or "date" or "content-encoding" or "content-range")
        {
            context.Error(0, $"\"{context.Arg(0)}\" is written by the server itself");
            return;
        }

        if (context.ArgCount == 3 && context.Arg(2) != "always")
        {
            context.Error(2, "the third parameter of \"add_header\" can only be \"always\"");
        }

        if (ValueTemplate.Compile(context, 1) is not { } value)
        {
            return;
        }

        if (value.IsConstant && !HttpSyntax.IsFieldValue(value.Constant.Span))
        {
            context.Error(1, "the header value contains characters that are not allowed");
        }

        context.Scope.Get<HeaderSettings>().Headers.Add(new AddedHeader(name, value, context.ArgCount == 3));
    }

    public static void SetInheritance(DirectiveContext context)
    {
        if (context.Arg(0) is not ("on" or "off" or "merge"))
        {
            context.Error(0, "\"add_header_inherit\" must be \"on\", \"off\" or \"merge\"");
        }

        context.Scope.Get<HeaderSettings>()._inheritance = context.Arg(0);
    }

    public static void SetExpires(DirectiveContext context)
    {
        HeaderSettings settings = context.Scope.Get<HeaderSettings>();
        settings.FromModification = context.ArgCount == 2;
        if (context.ArgCount == 2 && context.Arg(0) != "modified")
        {
            context.Error(0, "the first of two parameters of \"expires\" can only be \"modified\"");
        }

        int arg = context.ArgCount - 1;
        settings.Expires = ValueTemplate.Compile(context, arg);
        if (settings.Expires is { IsConstant: true } && !TryParse(context.Arg(arg), settings.FromModification, out _))
        {
            context.Error(arg, $"\"expires\" has an invalid time \"{context.Arg(arg)}\"");
        }
    }

    public void InheritFrom(IConfigSettings? outer)
    {
        if (outer is not HeaderSettings from)
        {
            return;
        }

        if (_inheritance == "merge")
        {
            Headers = [.. from.Headers, .. Headers];
        }
        else if (Headers.Count == 0 && _inheritance == "on")
        {
            Headers = from.Headers;
        }

        if (Expires is null)
        {
            Expires = from.Expires;
            FromModification = from.FromModification;
        }
    }

    public static bool TryParse(string text, bool fromModification, out Expiry expiry)
    {
        expiry = default;
        switch (text)
        {
            case "off" when !fromModification:
                return true;
            case "epoch" when !fromModification:
                expiry = new Expiry(ExpiryKind.Never, 0);
                return true;
            case "max" when !fromModification:
                expiry = new Expiry(ExpiryKind.Max, 0);
                return true;
        }

        bool timeOfDay = text.StartsWith('@') && !fromModification;
        bool negative = text.StartsWith('-');
        if (!ConfigValue.TryParseTime(text[(timeOfDay || negative || text.StartsWith('+') ? 1 : 0)..], out TimeSpan time)
            || time > TimeSpan.FromDays(timeOfDay ? 1 : 36500))
        {
            return false;
        }

        long seconds = (long)time.TotalSeconds;
        expiry = new Expiry(
            timeOfDay ? ExpiryKind.TimeOfDay : fromModification ? ExpiryKind.FromModification : ExpiryKind.FromNow, negative ? -seconds : seconds);
        return true;
    }
}

/// <summary>Adds <c>expires</c> and <c>add_header</c> to a response.</summary>
internal sealed class HeaderFilter : IHeadFilter
{
    private readonly AddedHeader[] _headers;
    private readonly ValueTemplate? _expires;
    private readonly bool _fromModification;
    private readonly Expiry? _constant;

    public HeaderFilter(HeaderSettings settings)
    {
        _headers = [.. settings.Headers];
        _expires = settings.Expires;
        _fromModification = settings.FromModification;
        if (_expires is { IsConstant: true } && HeaderSettings.TryParse(Encoding.UTF8.GetString(_expires.Constant.Span), _fromModification, out Expiry expiry))
        {
            _constant = expiry;
        }
    }

    public void OnHead(HttpExchange exchange)
    {
        bool usual = exchange.Status is 200 or 201 or 204 or 206 or 301 or 302 or 303 or 304 or 307 or 308;
        if (usual && _expires is not null)
        {
            AddExpires(exchange);
        }

        foreach (AddedHeader header in _headers)
        {
            if (!usual && !header.Always)
            {
                continue;
            }

            ReadOnlySpan<byte> value = header.Value.Evaluate(exchange).Span;
            if (!HttpSyntax.IsFieldValue(value))
            {
                throw new HttpFailure(400, $"the value for response header \"{Encoding.UTF8.GetString(header.Name)}\" contains characters that are not allowed");
            }

            if (KnownHeaders.Find(header.Name) == KnownHeader.ContentType)
            {
                exchange.ContentType = value.ToArray();
                continue;
            }

            // There can be only one of each of these.
            if (Ascii.EqualsIgnoreCase(header.Name, "last-modified"u8) || Ascii.EqualsIgnoreCase(header.Name, "etag"u8))
            {
                exchange.RemoveHeader(header.Name);
            }

            if (!value.IsEmpty)
            {
                exchange.AddHeader(header.Name, value);
            }
        }
    }

    private void AddExpires(HttpExchange exchange)
    {
        if ((_constant ?? Evaluate(exchange)) is not { Kind: not ExpiryKind.Off } expiry)
        {
            return;
        }

        exchange.RemoveHeader("Expires"u8);
        exchange.RemoveHeader("Cache-Control"u8);
        if (expiry.Kind == ExpiryKind.Never)
        {
            exchange.AddHeader("Expires"u8, "Thu, 01 Jan 1970 00:00:01 GMT"u8);
            exchange.AddHeader("Cache-Control"u8, "no-cache"u8);
            return;
        }

        if (expiry.Kind == ExpiryKind.Max)
        {
            exchange.AddHeader("Expires"u8, "Thu, 31 Dec 2037 23:55:55 GMT"u8);
            exchange.AddHeader("Cache-Control"u8, "max-age=315360000"u8);
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        long seconds = expiry.Seconds;
        if (expiry.Kind == ExpiryKind.FromModification)
        {
            if (exchange.LastModified is not { } modified)
            {
                return;
            }

            seconds += modified - now.ToUnixTimeSeconds();
        }
        else if (expiry.Kind == ExpiryKind.TimeOfDay)
        {
            seconds -= (long)DateTimeOffset.Now.TimeOfDay.TotalSeconds;
            seconds += seconds < 0 ? 86400 : 0;
        }

        Span<byte> text = stackalloc byte[32];
        if (Utf8Formatter.TryFormat(now.AddSeconds(seconds).UtcDateTime, text, out int length, new StandardFormat('R')))
        {
            exchange.AddHeader("Expires"u8, text[..length]);
        }

        if (seconds < 0)
        {
            exchange.AddHeader("Cache-Control"u8, "no-cache"u8);
            return;
        }

        var age = new ByteWriter(text);
        age.Append("max-age="u8);
        age.Append(seconds);
        exchange.AddHeader("Cache-Control"u8, age.Written);
    }

    private Expiry? Evaluate(HttpExchange exchange) =>
        HeaderSettings.TryParse(Encoding.UTF8.GetString(_expires!.Evaluate(exchange).Span), _fromModification, out Expiry expiry) ? expiry : null;
}
