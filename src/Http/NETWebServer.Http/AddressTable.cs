using System.Net;
using System.Net.Sockets;
using NETWebServer.Net;

namespace NETWebServer.Http;

/// <summary>An IP network such as <c>10.0.0.0/8</c>. IPv4 is kept in its IPv6 form, so one table holds both.</summary>
public readonly record struct AddressRange(UInt128 First, int PrefixLength)
{
    /// <summary>The length of the part that all IPv4 addresses share in their IPv6 form.</summary>
    internal const int Ipv4Prefix = 96;

    private static readonly UInt128 Ipv4Start = (UInt128)0xFFFF << 32;

    /// <summary>Reads an address, a network, or <c>all</c>.</summary>
    /// <returns>An empty list if the text is not valid.</returns>
    public static IReadOnlyList<AddressRange> Parse(string text, out bool hasHostBits)
    {
        ArgumentNullException.ThrowIfNull(text);
        hasHostBits = false;
        if (text == "all")
        {
            return [new AddressRange(UInt128.Zero, 0), new AddressRange(Ipv4Start, Ipv4Prefix)];
        }

        int slash = text.IndexOf('/', StringComparison.Ordinal);
        string address = slash < 0 ? text : text[..slash];

        // Four parts are required: .NET would read "10.1" as 10.0.0.1.
        if (!IPAddress.TryParse(address, out IPAddress? ip)
            || (ip.AddressFamily == AddressFamily.InterNetwork && address.Count(c => c == '.') != 3)
            || address.Contains('%', StringComparison.Ordinal))
        {
            return [];
        }

        int bits = ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        int prefix = bits;
        if (slash >= 0 && (!int.TryParse(text.AsSpan(slash + 1), System.Globalization.NumberStyles.None, null, out prefix) || prefix > bits))
        {
            return [];
        }

        prefix += 128 - bits;
        UInt128 value = ClientAddress.From(new IPEndPoint(ip, 0)).Address;
        UInt128 first = value & Mask(prefix);
        hasHostBits = first != value;
        return [new AddressRange(first, prefix)];
    }

    /// <summary>Whether the network contains an address from <see cref="KeyOf"/>. As in nginx, <c>::/0</c> has no IPv4 address in it.</summary>
    public bool Contains(UInt128 address) => (address & Mask(PrefixLength)) == First && (PrefixLength >= Ipv4Prefix || !IsIPv4(address));

    internal static bool IsIPv4(UInt128 address) => (address & Mask(Ipv4Prefix)) == Ipv4Start;

    internal static UInt128 Mask(int prefix) => prefix == 0 ? UInt128.Zero : UInt128.MaxValue << (128 - prefix);

    /// <summary>The address in its IPv6 form, for IPv4 as <c>::ffff:a.b.c.d</c>.</summary>
    public static UInt128 KeyOf(ClientAddress client) => client.IsIPv4 ? (client.Address & uint.MaxValue) | Ipv4Start : client.Address;
}

/// <summary>Finds the value of the smallest network that contains an address.</summary>
public sealed class AddressTable<T>
{
    private readonly SortedDictionary<int, Dictionary<UInt128, T>> _byPrefix = new(Comparer<int>.Create((a, b) => b.CompareTo(a)));

    /// <summary>Returns false if the network is already there.</summary>
    public bool Add(AddressRange range, T value)
    {
        if (!_byPrefix.TryGetValue(range.PrefixLength, out Dictionary<UInt128, T>? same))
        {
            _byPrefix.Add(range.PrefixLength, same = []);
        }

        return same.TryAdd(range.First, value);
    }

    public bool TryFind(ClientAddress client, out T? value)
    {
        UInt128 address = AddressRange.KeyOf(client);
        bool isIPv4 = AddressRange.IsIPv4(address);
        foreach ((int prefix, Dictionary<UInt128, T> ranges) in _byPrefix)
        {
            if (isIPv4 && prefix < AddressRange.Ipv4Prefix)
            {
                break;
            }

            if (ranges.TryGetValue(address & AddressRange.Mask(prefix), out value))
            {
                return true;
            }
        }

        value = default;
        return false;
    }
}
