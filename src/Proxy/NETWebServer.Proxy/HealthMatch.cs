using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Http;
using NETWebServer.Protocols.Http1;
using NETWebServer.Upstream;

namespace NETWebServer.Proxy;

/// <summary>One <c>match</c> block: what a good answer to a health check looks like.</summary>
internal sealed class HealthMatch : IConfigSettings, IHealthRule
{
    private const string Block = "match";
    private static readonly string[] Inside = [Block];

    private readonly List<(int From, int To)> _statuses = [];
    private readonly List<HeaderRule> _headers = [];
    private readonly List<(ByteRegex Regex, bool Not)> _bodies = [];
    private bool _notStatus;

    public static IReadOnlyList<DirectiveSpec> Directives { get; } =
    [
        new(Block, ["http"], 1, 1, _ => { }) { Opens = Block, Repeatable = true },
        new("status", Inside, 1, 50, SetStatus),
        new("header", Inside, 1, 3, AddHeader) { Repeatable = true },
        new("body", Inside, 2, 2, AddBody) { Repeatable = true },
    ];

    public bool ReadsBody => _bodies.Count > 0;

    public void InheritFrom(IConfigSettings? outer)
    {
    }

    public string? CheckHead(Http1ResponseParser response, ReadOnlySpan<byte> head)
    {
        int status = response.Status;
        bool isListed = _statuses.Exists(s => status >= s.From && status <= s.To);
        if (_statuses.Count == 0 ? status is < 200 or >= 400 : isListed == _notStatus)
        {
            return $"it answered with status {status}";
        }

        foreach (HeaderRule rule in _headers)
        {
            bool isGood = rule.Not;
            foreach (ref readonly HeaderField field in response.Headers)
            {
                if (Ascii.EqualsIgnoreCase(field.Name.In(head), rule.Name) && rule.Fits(field.Value.In(head)))
                {
                    isGood = !rule.Not;
                    break;
                }
            }

            if (!isGood)
            {
                return $"the header \"{Encoding.ASCII.GetString(rule.Name)}\" of its answer is not as it should be";
            }
        }

        return null;
    }

    public string? CheckBody(ReadOnlySpan<byte> body)
    {
        foreach ((ByteRegex regex, bool not) in _bodies)
        {
            if (regex.IsMatch(body) == not)
            {
                return $"the body of its answer {(not ? "matches" : "does not match")} \"{regex.Pattern}\"";
            }
        }

        return null;
    }

    private static HealthMatch Of(DirectiveContext c) => c.Scope.Get<HealthMatch>();

    private static void SetStatus(DirectiveContext c)
    {
        HealthMatch match = Of(c);
        int first = c.Arg(0) == "!" ? 1 : 0;
        match._notStatus = first == 1;
        if (first == c.ArgCount)
        {
            c.Error("\"status\" needs at least one status");
        }

        for (int i = first; i < c.ArgCount; i++)
        {
            string[] ends = c.Arg(i).Split('-');
            if (ends.Length <= 2 && ConfigValue.TryParseDigits(ends[0], out long from) && ConfigValue.TryParseDigits(ends[^1], out long to) && from is >= 100 && to <= 599 && from <= to)
            {
                match._statuses.Add(((int)from, (int)to));
            }
            else
            {
                c.Error(i, $"invalid status \"{c.Arg(i)}\"");
            }
        }
    }

    /// <summary><c>header Name;</c>, <c>header ! Name;</c>, or <c>header Name = value;</c> with <c>=</c>, <c>!=</c>, <c>~</c> or <c>!~</c>.</summary>
    private static void AddHeader(DirectiveContext c)
    {
        bool isAbsent = c.ArgCount == 2 && c.Arg(0) == "!";
        byte[] name = Encoding.UTF8.GetBytes(c.Arg(isAbsent ? 1 : 0));
        if (!HttpSyntax.IsToken(name) || (c.ArgCount == 2 && !isAbsent))
        {
            c.Error("\"header\" takes a name, \"! name\", or a name with \"=\", \"!=\", \"~\" or \"!~\" and a value");
            return;
        }

        if (c.ArgCount < 3)
        {
            Of(c)._headers.Add(new HeaderRule(name, null, null, isAbsent));
            return;
        }

        ByteRegex? regex = null;
        switch (c.Arg(1))
        {
            case "=" or "!=":
                break;
            case "~" or "!~":
                regex = ReadRegex(c, 2);
                if (regex is null)
                {
                    return;
                }

                break;
            default:
                c.Error(1, $"\"{c.Arg(1)}\" must be \"=\", \"!=\", \"~\" or \"!~\"");
                return;
        }

        Of(c)._headers.Add(new HeaderRule(name, regex is null ? Encoding.UTF8.GetBytes(c.Arg(2)) : null, regex, c.Arg(1)[0] == '!'));
    }

    private static void AddBody(DirectiveContext c)
    {
        if (c.Arg(0) is not ("~" or "!~"))
        {
            c.Error(0, $"\"{c.Arg(0)}\" must be \"~\" or \"!~\"");
        }
        else if (ReadRegex(c, 1) is { } regex)
        {
            Of(c)._bodies.Add((regex, c.Arg(0) == "!~"));
        }
    }

    private static ByteRegex? ReadRegex(DirectiveContext c, int arg)
    {
        ByteRegex? regex = ByteRegex.Create(c.Arg(arg), ignoreCase: false, out string? error);
        if (regex is null)
        {
            c.Error(arg, error!);
        }

        return regex;
    }

    /// <param name="Name">The header.</param>
    /// <param name="Value">What its value must be, or null.</param>
    /// <param name="Regex">What its value must match, or null.</param>
    /// <param name="Not">Whether there must be no such header.</param>
    private sealed record HeaderRule(byte[] Name, byte[]? Value, ByteRegex? Regex, bool Not)
    {
        public bool Fits(ReadOnlySpan<byte> value) => Regex?.IsMatch(value) ?? (Value is null || value.SequenceEqual(Value));
    }
}
