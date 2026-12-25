using NETWebServer.Configuration;

namespace NETWebServer.Http.Access;

/// <summary>The <c>allow</c> and <c>deny</c> lines of one block. The first that matches decides.</summary>
internal sealed class AddressRules : IConfigSettings
{
    public List<(AddressRange Range, bool Allow)> Rules { get; private set; } = [];

    public static void Add(DirectiveContext context, bool allow)
    {
        IReadOnlyList<AddressRange> ranges = AddressRange.Parse(context.Arg(0), out bool hasHostBits);
        if (ranges.Count == 0)
        {
            context.Error(0, $"\"{context.Arg(0)}\" is not an address, a network or \"all\"");
        }
        else if (hasHostBits)
        {
            // nginx only warns and widens the rule, which is rarely what was meant.
            context.Error(0, $"network \"{context.Arg(0)}\" has address bits outside its prefix");
        }

        context.Scope.Get<AddressRules>().Rules.AddRange(ranges.Select(r => (r, allow)));
    }

    public void InheritFrom(IConfigSettings? outer)
    {
        if (Rules.Count == 0 && outer is not null)
        {
            Rules = ((AddressRules)outer).Rules;
        }
    }
}

internal sealed class AddressHandler(AddressRules settings) : IAccessRule
{
    private readonly (AddressRange Range, bool Allow)[] _rules = [.. settings.Rules];

    public ValueTask<AccessResult> CheckAsync(HttpExchange exchange)
    {
        UInt128 address = AddressRange.KeyOf(exchange.Client);
        foreach ((AddressRange range, bool allow) in _rules)
        {
            if (range.Contains(address))
            {
                if (allow)
                {
                    return new ValueTask<AccessResult>(AccessResult.Allowed);
                }

                ErrorPages.Set(exchange, 403);
                return new ValueTask<AccessResult>(AccessResult.Denied);
            }
        }

        return new ValueTask<AccessResult>(AccessResult.NoOpinion);
    }
}
