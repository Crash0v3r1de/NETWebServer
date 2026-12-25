namespace NETWebServer.Upstream.Balancing;

/// <summary>
/// Chooses the best server among those that can be used now. The group's lock is held during
/// every call.
/// </summary>
internal abstract class Balancer(UpstreamGroup group)
{
    /// <summary>After so many unlucky results the hash and random methods use round robin, as in nginx.</summary>
    protected const int MaxSearches = 20;

    /// <summary>Weights are multiplied by this, so that a server can start with less than a weight of one.</summary>
    private const int WeightScale = 256;

    protected UpstreamGroup Group { get; } = group;

    /// <summary>The servers that are not for emergencies, in the order of the configuration.</summary>
    protected Peer[] Primary { get; private set; } = [];

    private Peer[] Backup { get; set; } = [];

    public static Balancer Create(UpstreamGroup group) => group.Settings.Method switch
    {
        BalancingMethod.LeastConnections => new LeastConnections(group),
        BalancingMethod.LeastTimeToHead or BalancingMethod.LeastTimeToEnd => new LeastTime(group),
        BalancingMethod.ClientAddress => new ClientAddressHash(group),
        BalancingMethod.Hash => new KeyHash(group),
        BalancingMethod.ConsistentHash => new ConsistentHash(group),
        BalancingMethod.Random or BalancingMethod.RandomLeastConnections or BalancingMethod.RandomLeastTimeToHead or BalancingMethod.RandomLeastTimeToEnd => new RandomChoice(group),
        _ => new RoundRobin(group),
    };

    /// <summary>Tells which servers there are, at the start and when names lead to other addresses.</summary>
    public virtual void SetPeers(Peer[] peers)
    {
        Primary = [.. peers.Where(p => !p.Server.IsBackup)];
        Backup = [.. peers.Where(p => p.Server.IsBackup)];
    }

    /// <param name="choice">The request.</param>
    /// <param name="now">The current time.</param>
    /// <param name="busy">Set if a server could be used if it had fewer requests.</param>
    public Peer? Pick(Choice choice, long now, ref bool busy) =>
        PickPrimary(choice, now, ref busy) ?? PickFrom(Backup, choice, now, ref busy);

    protected abstract Peer? PickPrimary(Choice choice, long now, ref bool busy);

    /// <summary>Chooses from some of the servers. Backup servers get the same method where it needs no key.</summary>
    protected virtual Peer? PickFrom(Peer[] peers, Choice choice, long now, ref bool busy) => PickInTurn(peers, choice, now, ref busy);

    /// <summary>nginx's smooth weighted round robin, which mixes the servers instead of sending blocks of requests to each.</summary>
    protected Peer? PickInTurn(Peer[] peers, Choice choice, long now, ref bool busy)
    {
        Peer? best = null;
        long total = 0;
        foreach (Peer peer in peers)
        {
            if (Group.CanUse(peer, choice, now, ref busy))
            {
                total += Advance(peer, now);
                if (best is null || peer.CurrentWeight > best.CurrentWeight)
                {
                    best = peer;
                }
            }
        }

        if (best is not null)
        {
            best.CurrentWeight -= total;
        }

        return best;
    }

    /// <summary>One step of round robin for one server. Returns its weight.</summary>
    protected static long Advance(Peer peer, long now)
    {
        long weight = Ramp(peer, (long)peer.EffectiveWeight * WeightScale, now);
        peer.CurrentWeight += weight;
        if (peer.EffectiveWeight < peer.Server.Weight)
        {
            peer.EffectiveWeight++;
        }

        return weight;
    }

    /// <summary>The configured weight, or less while the server starts slowly.</summary>
    protected static long WeightOf(Peer peer, long now) => Ramp(peer, (long)peer.Server.Weight * WeightScale, now);

    private static long Ramp(Peer peer, long weight, long now)
    {
        if (peer.RampStart == 0)
        {
            return weight;
        }

        long length = (long)peer.Server.SlowStart.TotalMilliseconds;
        long passed = now - peer.RampStart;
        if (passed >= length)
        {
            peer.RampStart = 0;
            return weight;
        }

        return Math.Max(weight * passed / length, 1);
    }
}

/// <summary>Every server in turn, by weight.</summary>
internal sealed class RoundRobin(UpstreamGroup group) : Balancer(group)
{
    protected override Peer? PickPrimary(Choice choice, long now, ref bool busy) => PickInTurn(Primary, choice, now, ref busy);
}

/// <summary>The server with the fewest requests for its weight, and round robin among equals. The same steps as in nginx.</summary>
internal sealed class LeastConnections(UpstreamGroup group) : Balancer(group)
{
    protected override Peer? PickPrimary(Choice choice, long now, ref bool busy) => PickFrom(Primary, choice, now, ref busy);

    protected override Peer? PickFrom(Peer[] peers, Choice choice, long now, ref bool busy)
    {
        int first = -1;
        bool many = false;
        for (int i = 0; i < peers.Length; i++)
        {
            Peer peer = peers[i];
            if (Group.CanUse(peer, choice, now, ref busy))
            {
                long difference = first < 0 ? -1 : Compare(peer, peers[first], now);
                if (difference < 0)
                {
                    first = i;
                    many = false;
                }
                else if (difference == 0)
                {
                    many = true;
                }
            }
        }

        if (first < 0 || !many)
        {
            return first < 0 ? null : peers[first];
        }

        Peer best = peers[first];
        long total = 0;
        for (int i = first; i < peers.Length; i++)
        {
            Peer peer = peers[i];
            if (Group.CanUse(peer, choice, now, ref busy) && Compare(peer, best, now) == 0)
            {
                total += Advance(peer, now);
                best = peer.CurrentWeight > best.CurrentWeight ? peer : best;
            }
        }

        best.CurrentWeight -= total;
        return best;
    }

    /// <summary>Negative if the first server has less to do for its weight.</summary>
    public static long Compare(Peer a, Peer b, long now) => (a.Active * WeightOf(b, now)) - (b.Active * WeightOf(a, now));
}

/// <summary>The server that is expected to finish first: its usual time, times the requests it would have then, for its weight.</summary>
internal sealed class LeastTime(UpstreamGroup group) : Balancer(group)
{
    /// <summary>After this time without a new measurement half of the old one is left, so that a server gets another chance.</summary>
    private const double HalfLifeMs = 10_000;

    protected override Peer? PickPrimary(Choice choice, long now, ref bool busy) => PickFrom(Primary, choice, now, ref busy);

    protected override Peer? PickFrom(Peer[] peers, Choice choice, long now, ref bool busy)
    {
        double usual = UsualMs(peers);
        double least = double.MaxValue;
        foreach (Peer peer in peers)
        {
            if (Group.CanUse(peer, choice, now, ref busy))
            {
                least = Math.Min(least, Cost(peer, usual, now));
            }
        }

        // Round robin among equals, which matters while nothing is known yet.
        Peer? best = null;
        long total = 0;
        foreach (Peer peer in peers)
        {
            if (Group.CanUse(peer, choice, now, ref busy) && Cost(peer, usual, now) <= least)
            {
                total += Advance(peer, now);
                best = best is null || peer.CurrentWeight > best.CurrentWeight ? peer : best;
            }
        }

        if (best is not null)
        {
            best.CurrentWeight -= total;
        }

        return best;
    }

    /// <summary>What to expect of a server that has not answered yet: the average of the others.</summary>
    public static double UsualMs(Peer[] peers)
    {
        double sum = 0;
        int count = 0;
        foreach (Peer peer in peers)
        {
            if (peer.AverageMs >= 0)
            {
                sum += peer.AverageMs;
                count++;
            }
        }

        return count == 0 ? 0 : sum / count;
    }

    public static double Cost(Peer peer, double usualMs, long now)
    {
        double time = peer.AverageMs < 0 ? usualMs : peer.AverageMs * Math.Pow(0.5, (now - peer.MeasuredAt) / HalfLifeMs);

        // One millisecond more, because times below that are all zero.
        return (time + 1) * (peer.Active + 1) / WeightOf(peer, now);
    }

    public static void Measure(Peer peer, long milliseconds, long now)
    {
        peer.AverageMs = peer.AverageMs < 0 ? milliseconds : peer.AverageMs + ((milliseconds - peer.AverageMs) / 8);
        peer.MeasuredAt = now;
    }
}

/// <summary>A random server, or the better one of two.</summary>
internal sealed class RandomChoice(UpstreamGroup group) : Balancer(group)
{
    private long[] _ends = [];

    public override void SetPeers(Peer[] peers)
    {
        base.SetPeers(peers);
        long end = 0;
        _ends = [.. Primary.Select(p => end += p.Server.Weight)];
    }

    protected override Peer? PickPrimary(Choice choice, long now, ref bool busy)
    {
        bool two = Group.Settings.Method != BalancingMethod.Random;
        Peer? first = null;
        for (int search = 0; Primary.Length > 1 && search <= MaxSearches; search++)
        {
            // Not a secret: clients gain nothing by knowing which server comes next.
            int index = Array.BinarySearch(_ends, Random.Shared.NextInt64(_ends[^1]) + 1);
            Peer peer = Primary[index < 0 ? ~index : index];
            if (ReferenceEquals(peer, first) || !Group.CanUse(peer, choice, now, ref busy))
            {
                continue;
            }

            if (!two || first is not null)
            {
                return first is null || IsBetter(peer, first, now) ? peer : first;
            }

            first = peer;
        }

        return first ?? PickInTurn(Primary, choice, now, ref busy);
    }

    /// <summary>Among equals the first one stays, because it was drawn by weight.</summary>
    private bool IsBetter(Peer a, Peer b, long now)
    {
        if (Group.Settings.Method == BalancingMethod.RandomLeastConnections)
        {
            return LeastConnections.Compare(a, b, now) < 0;
        }

        double usual = LeastTime.UsualMs(Primary);
        return LeastTime.Cost(a, usual, now) < LeastTime.Cost(b, usual, now);
    }
}
