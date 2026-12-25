using NETWebServer.Configuration;
using NETWebServer.Net;

namespace NETWebServer.Http;

/// <summary>The <c>allow</c> and <c>deny</c> lines of one block. The first that matches decides.</summary>
public sealed class AddressRules : IConfigSettings
{
    private List<(AddressRange Range, bool Allow)> _rules = [];

    public bool IsEmpty => _rules.Count == 0;

    /// <summary>Whether a client is let in, or null if no line is about its address.</summary>
    public bool? Check(ClientAddress client)
    {
        UInt128 address = AddressRange.KeyOf(client);
        foreach ((AddressRange range, bool allow) in _rules)
        {
            if (range.Contains(address))
            {
                return allow;
            }
        }

        return null;
    }

    public static void Add(DirectiveContext context, bool allow)
    {
        ArgumentNullException.ThrowIfNull(context);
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

        context.Scope.Get<AddressRules>()._rules.AddRange(ranges.Select(r => (r, allow)));
    }

    public void InheritFrom(IConfigSettings? outer)
    {
        if (_rules.Count == 0 && outer is not null)
        {
            _rules = ((AddressRules)outer)._rules;
        }
    }
}
