using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Core;
using NETWebServer.Net;

namespace NETWebServer.Http.Rewrite;

/// <summary><c>map source $variable { value result; }</c></summary>
internal static class MapDirective
{
    public static void Apply(DirectiveContext context)
    {
        ValueTemplate? source = ValueTemplate.Compile(context, 0);
        string? name = HttpVariables.NameIn(context, 1);
        if (source is null || name is null)
        {
            return;
        }

        var exact = new Dictionary<string, ValueTemplate>(StringComparer.OrdinalIgnoreCase);
        var hosts = new HostNames<ValueTemplate>();
        var hostResults = new List<ValueTemplate>();
        var patterns = new List<(ByteRegex Regex, int[] Slots, ValueTemplate Result)>();
        ValueTemplate? fallback = null;
        bool useHosts = context.Entries.Any(e => e.Name == "hostnames");
        foreach (ConfigDirective entry in context.Entries)
        {
            if (entry is { Args.Count: 0, Name: "hostnames" or "volatile" })
            {
                continue;
            }

            if (entry.Args.Count != 1 || entry.Block is not null)
            {
                context.Error(entry, "a line in \"map\" needs one value and one result");
                continue;
            }

            if (Template(context, entry) is not { } result)
            {
                continue;
            }

            string key = entry.Name;
            bool added = true;
            if (key == "default")
            {
                added = fallback is null;
                fallback = result;
            }
            else if (key.StartsWith('~'))
            {
                bool ignoreCase = key.StartsWith("~*", StringComparison.Ordinal);
                if (ByteRegex.Create(key[(ignoreCase ? 2 : 1)..], ignoreCase, out string? error) is not { } regex)
                {
                    context.Error(entry, error!);
                    continue;
                }

                HttpCoreSettings.WarnIfSlow(context, regex);
                patterns.Add((regex, HttpVariables.Of(context.Scope).DeclareGroups(regex, context.Error), result));
            }
            else if (useHosts && HostName.Parse(key, out _) is { Kind: not HostNameKind.Exact } host)
            {
                added = hosts.Add(host, result);
                hostResults.Add(result);
            }
            else
            {
                // A backslash allows the special words themselves, as in nginx.
                added = exact.TryAdd(key.StartsWith('\\') ? key[1..] : key, result);
            }

            if (!added)
            {
                context.Error(entry, $"\"{key}\" is there twice");
            }
        }

        var map = new Map(source, exact, hosts, [.. patterns], fallback);
        if (!HttpVariables.Of(context.Scope).Define(name, map.Write))
        {
            context.Error(1, $"variable \"${name}\" already exists");
        }

        HttpVariables.Of(context.Scope).MarkSources(name, [source, fallback, .. exact.Values, .. patterns.Select(p => p.Result), .. hostResults]);
    }

    internal static ValueTemplate? Template(DirectiveContext context, ConfigDirective entry)
    {
        ValueTemplate? result = ValueTemplate.Compile(
            entry.Arg(entry.Args.Count - 1), HttpVariables.Of(context.Scope), entry.Args[^1].Location, out string? error);
        if (result is null)
        {
            context.Error(entry, error!);
        }

        return result;
    }

    private sealed class Map(
        ValueTemplate source,
        Dictionary<string, ValueTemplate> exact,
        HostNames<ValueTemplate> hosts,
        (ByteRegex Regex, int[] Slots, ValueTemplate Result)[] patterns,
        ValueTemplate? fallback)
    {
        private const int MaxSourceBytes = 32 * 1024;

        public bool Write(HttpExchange exchange, ref ByteWriter writer)
        {
            byte[] bytes = System.Buffers.ArrayPool<byte>.Shared.Rent(MaxSourceBytes);
            char[] text = System.Buffers.ArrayPool<char>.Shared.Rent(MaxSourceBytes);
            try
            {
                var value = new ByteWriter(bytes);
                source.Write(exchange, ref value);
                if (value.Truncated)
                {
                    throw new HttpFailure(500, "the source value of a map is too long");
                }

                ValueTemplate? result = Find(exchange, value.Written, text);
                if (result is null)
                {
                    return false;
                }

                int before = writer.Length;
                result.Write(exchange, ref writer);
                return writer.Length > before;
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(bytes);
                System.Buffers.ArrayPool<char>.Shared.Return(text);
            }
        }

        private ValueTemplate? Find(HttpExchange exchange, ReadOnlySpan<byte> value, char[] text)
        {
            if (Encoding.UTF8.TryGetChars(value, text, out int length)
                && exact.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(text.AsSpan(0, length), out ValueTemplate? result))
            {
                return result;
            }

            if (hosts.Find(value, null) is { } byHost)
            {
                return byHost;
            }

            foreach ((ByteRegex regex, int[] slots, ValueTemplate found) in patterns)
            {
                if (regex.Match(exchange, value, slots))
                {
                    return found;
                }
            }

            return fallback;
        }
    }
}

/// <summary><c>geo [$address] $variable { network result; }</c></summary>
internal static class GeoDirective
{
    public static void Apply(DirectiveContext context)
    {
        ValueTemplate? source = context.ArgCount == 2 ? ValueTemplate.Compile(context, 0) : null;
        string? name = HttpVariables.NameIn(context, context.ArgCount - 1);
        if (name is null)
        {
            return;
        }

        var table = new AddressTable<byte[]>();
        byte[] fallback = [];
        foreach (ConfigDirective entry in context.Entries)
        {
            if (entry.Args.Count != 1 || entry.Block is not null)
            {
                context.Error(entry, "a line in \"geo\" needs one network and one result; \"ranges\", \"delete\" and \"proxy\" are not supported");
                continue;
            }

            byte[] result = Encoding.UTF8.GetBytes(entry.Arg(0));
            if (entry.Name == "default")
            {
                fallback = result;
                continue;
            }

            IReadOnlyList<AddressRange> ranges = AddressRange.Parse(entry.Name, out bool hasHostBits);
            if (ranges.Count == 0 || hasHostBits)
            {
                context.Error(entry, hasHostBits ? $"network \"{entry.Name}\" has address bits outside its prefix" : $"invalid network \"{entry.Name}\"");
            }
            else if (!ranges.All(r => table.Add(r, result)))
            {
                context.Error(entry, $"network \"{entry.Name}\" is there twice");
            }
        }

        bool added = HttpVariables.Of(context.Scope).Define(name, (e, ref w) =>
        {
            ClientAddress client = source is null ? e.Client : Parse(source, e);
            byte[] value = table.TryFind(client, out byte[]? found) ? found! : fallback;
            w.Append(value);
            return value.Length > 0;
        });
        if (!added)
        {
            context.Error(context.ArgCount - 1, $"variable \"${name}\" already exists");
        }
    }

    private static ClientAddress Parse(ValueTemplate source, HttpExchange exchange)
    {
        Span<byte> bytes = stackalloc byte[64];
        var writer = new ByteWriter(bytes);
        source.Write(exchange, ref writer);

        // An address that cannot be read counts as 255.255.255.255, as in nginx.
        return !writer.Truncated && System.Net.IPAddress.TryParse(writer.Written, out System.Net.IPAddress? address)
            ? ClientAddress.From(new System.Net.IPEndPoint(address, 0))
            : ClientAddress.From(new System.Net.IPEndPoint(System.Net.IPAddress.Broadcast, 0));
    }
}

/// <summary><c>split_clients value $variable { 10% result; * result; }</c></summary>
internal static class SplitClientsDirective
{
    public static void Apply(DirectiveContext context)
    {
        ValueTemplate? source = ValueTemplate.Compile(context, 0);
        string? name = HttpVariables.NameIn(context, 1);
        if (source is null || name is null)
        {
            return;
        }

        var parts = new List<(uint End, ValueTemplate Result)>();
        decimal sum = 0;
        foreach (ConfigDirective entry in context.Entries)
        {
            if (entry.Args.Count != 1 || entry.Block is not null || MapDirective.Template(context, entry) is not { } result)
            {
                context.Error(entry, "a line in \"split_clients\" needs a share and a result");
                continue;
            }

            if (entry.Name == "*")
            {
                sum = 100;
            }
            else if (entry.Name.EndsWith('%')
                && decimal.TryParse(entry.Name.AsSpan(0, entry.Name.Length - 1), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal share)
                && share > 0
                && sum + share <= 100)
            {
                sum += share;
            }
            else
            {
                context.Error(entry, $"invalid share \"{entry.Name}\", or more than 100% in total");
                continue;
            }

            parts.Add(((uint)(sum * uint.MaxValue / 100), result));
        }

        bool added = HttpVariables.Of(context.Scope).Define(name, (e, ref w) =>
        {
            byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(4096);
            try
            {
                var value = new ByteWriter(buffer);
                source.Write(e, ref value);
                uint hash = Murmur2(value.Written);
                foreach ((uint end, ValueTemplate result) in parts)
                {
                    if (hash < end || end == uint.MaxValue)
                    {
                        result.Write(e, ref w);
                        return true;
                    }
                }

                return false;
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
        });
        if (!added)
        {
            context.Error(1, $"variable \"${name}\" already exists");
        }

        HttpVariables.Of(context.Scope).MarkSources(name, [source, .. parts.Select(p => p.Result)]);
    }

    /// <summary>The hash nginx uses, so that both servers put a client in the same group.</summary>
    internal static uint Murmur2(ReadOnlySpan<byte> data)
    {
        const uint M = 0x5bd1e995;
        uint hash = (uint)data.Length;
        while (data.Length >= 4)
        {
            uint k = BinaryPrimitives.ReadUInt32LittleEndian(data) * M;
            k = (k ^ (k >> 24)) * M;
            hash = (hash * M) ^ k;
            data = data[4..];
        }

        if (!data.IsEmpty)
        {
            for (int i = data.Length - 1; i >= 0; i--)
            {
                hash ^= (uint)data[i] << (8 * i);
            }

            hash *= M;
        }

        hash = (hash ^ (hash >> 13)) * M;
        return hash ^ (hash >> 15);
    }
}
