using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace NETWebServer.Upstream.Balancing;

/// <summary>Finds a server by a number, so that the same number leads to the same server. The base of the hash methods.</summary>
internal abstract class HashBalancer(UpstreamGroup group) : Balancer(group)
{
    private uint _totalWeight;

    public override void SetPeers(Peer[] peers)
    {
        base.SetPeers(peers);

        // Servers that are down keep their place, so that the others keep their clients.
        _totalWeight = (uint)Primary.Sum(p => (long)p.Server.Weight);
    }

    protected override Peer? PickPrimary(Choice choice, long now, ref bool busy)
    {
        while (Primary.Length > 1 && !choice.Key.IsEmpty && choice.Searches <= MaxSearches)
        {
            uint position = Next(choice) % _totalWeight;
            int index = 0;
            while (position >= Primary[index].Server.Weight)
            {
                position -= (uint)Primary[index].Server.Weight;
                index++;
            }

            if (Group.CanUse(Primary[index], choice, now, ref busy))
            {
                return Primary[index];
            }

            choice.Searches++;
        }

        return PickInTurn(Primary, choice, now, ref busy);
    }

    /// <summary>The next number for the request.</summary>
    protected abstract uint Next(Choice choice);
}

/// <summary><c>ip_hash</c>: the same numbers as in nginx, from the first three bytes of an IPv4 address or a whole IPv6 address.</summary>
internal sealed class ClientAddressHash(UpstreamGroup group) : HashBalancer(group)
{
    protected override uint Next(Choice choice)
    {
        uint hash = choice.Hashes > 0 ? choice.Hash : 89;
        foreach (byte part in choice.Key.Span)
        {
            hash = ((hash * 113) + part) % 6271;
        }

        choice.Hashes++;
        choice.Hash = hash;
        return hash;
    }
}

/// <summary><c>hash</c>: the same numbers as in nginx and Cache::Memcached.</summary>
internal sealed class KeyHash(UpstreamGroup group) : HashBalancer(group)
{
    private const int MaxNumberChars = 10;

    protected override uint Next(Choice choice)
    {
        uint state = Crc32.Start;
        if (choice.Hashes > 0)
        {
            // Later searches put their number in front of the key.
            Span<byte> number = stackalloc byte[MaxNumberChars];
            choice.Hashes.TryFormat(number, out int length, default, CultureInfo.InvariantCulture);
            state = Crc32.Add(state, number[..length]);
        }

        choice.Hashes++;
        choice.Hash += (Crc32.End(Crc32.Add(state, choice.Key.Span)) >> 16) & 0x7FFF;
        return choice.Hash;
    }
}

/// <summary><c>hash ... consistent</c>: every server has many places on a ring, the same ones as in nginx and Cache::Memcached::Fast.</summary>
internal sealed class ConsistentHash(UpstreamGroup group) : Balancer(group)
{
    /// <summary>Places for each unit of weight.</summary>
    public const int PointsPerWeight = 160;

    private uint[] _hashes = [];
    private string[] _servers = [];

    public override void SetPeers(Peer[] peers)
    {
        base.SetPeers(peers);
        var points = new List<(uint Hash, string Server)>();
        Span<byte> previous = stackalloc byte[4];
        foreach (Peer peer in Primary)
        {
            string server = PlaceOf(peer);
            uint start = Crc32.Add(Crc32.Start, NameForHash(server));
            previous.Clear();
            for (int i = 0; i < peer.Server.Weight * PointsPerWeight; i++)
            {
                uint hash = Crc32.End(Crc32.Add(start, previous));
                points.Add((hash, server));
                BinaryPrimitives.WriteUInt32LittleEndian(previous, hash);
            }
        }

        // A stable order, so that the first of two equal numbers wins, as in nginx.
        (uint Hash, string Server)[] sorted = [.. points.OrderBy(p => p.Hash).DistinctBy(p => p.Hash)];
        _hashes = [.. sorted.Select(p => p.Hash)];
        _servers = [.. sorted.Select(p => p.Server)];
    }

    protected override Peer? PickPrimary(Choice choice, long now, ref bool busy)
    {
        if (Primary.Length < 2 || choice.Key.IsEmpty)
        {
            return PickInTurn(Primary, choice, now, ref busy);
        }

        if (choice.Hashes == 0)
        {
            int found = Array.BinarySearch(_hashes, Crc32.End(Crc32.Add(Crc32.Start, choice.Key.Span)));
            choice.Hash = (uint)(found < 0 ? ~found : found);
            choice.Hashes++;
        }

        for (; choice.Searches <= MaxSearches; choice.Searches++, choice.Hash++)
        {
            // Several addresses may belong to one place.
            string server = _servers[choice.Hash % (uint)_servers.Length];
            Peer? best = null;
            long total = 0;
            foreach (Peer peer in Primary)
            {
                if (PlaceOf(peer) == server && Group.CanUse(peer, choice, now, ref busy))
                {
                    total += Advance(peer, now);
                    best = best is null || peer.CurrentWeight > best.CurrentWeight ? peer : best;
                }
            }

            if (best is not null)
            {
                best.CurrentWeight -= total;
                return best;
            }
        }

        return PickInTurn(Primary, choice, now, ref busy);
    }

    private static string PlaceOf(Peer peer) => peer.Server.Name;

    /// <summary>Host and port with a zero byte between them, or the path of a local socket and a zero byte.</summary>
    private static byte[] NameForHash(string server)
    {
        if (server.StartsWith("unix:", StringComparison.OrdinalIgnoreCase))
        {
            return Encoding.UTF8.GetBytes(server[5..] + "\0");
        }

        int colon = server.LastIndexOf(':');
        bool hasPort = colon >= 0 && !server.AsSpan(colon + 1).ContainsAnyExceptInRange('0', '9');
        return Encoding.UTF8.GetBytes(hasPort ? $"{server[..colon]}\0{server[(colon + 1)..]}" : server + "\0");
    }
}

/// <summary>The checksum of zip files, which nginx uses to spread keys. It protects nothing.</summary>
internal static class Crc32
{
    public const uint Start = 0xFFFFFFFF;

    private static readonly uint[] Table = [.. Enumerable.Range(0, 256).Select(MakeEntry)];

    public static uint Add(uint state, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
        {
            state = Table[(state ^ b) & 0xFF] ^ (state >> 8);
        }

        return state;
    }

    public static uint End(uint state) => ~state;

    private static uint MakeEntry(int index)
    {
        uint value = (uint)index;
        for (int bit = 0; bit < 8; bit++)
        {
            value = (value & 1) != 0 ? 0xEDB88320 ^ (value >> 1) : value >> 1;
        }

        return value;
    }
}
