using NETWebServer.Core;

namespace NETWebServer.Store;

/// <summary>What makes two zones the same one.</summary>
/// <param name="Kind">What it counts.</param>
/// <param name="Name">The name in the configuration.</param>
/// <param name="Bytes">Its size.</param>
/// <param name="Key">The text of the key. Counters for another key would mean nothing.</param>
public readonly record struct ZoneId(ZoneKind Kind, string Name, long Bytes, string Key);

/// <summary>The zones in use. A zone lives as long as some configuration uses it, so its counters survive a reload.</summary>
public sealed class ZoneRegistry(MemoryBudget budget)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<ZoneId, (LimitZone Zone, int Users)> _zones = [];

    /// <summary>The zones in use now.</summary>
    public IReadOnlyList<(ZoneId Id, LimitZone Zone)> All
    {
        get
        {
            lock (_lock)
            {
                return [.. _zones.Select(z => (z.Key, z.Value.Zone))];
            }
        }
    }

    /// <summary>Finds or creates a zone. Returns null if the memory budget has no room for it.</summary>
    public LimitZone? Acquire(ZoneId id)
    {
        lock (_lock)
        {
            if (_zones.TryGetValue(id, out (LimitZone Zone, int Users) found))
            {
                _zones[id] = (found.Zone, found.Users + 1);
                return found.Zone;
            }

            if (!budget.TryCharge(MemoryUse.Store, id.Bytes))
            {
                return null;
            }

            var zone = new LimitZone(id.Kind, id.Bytes);
            _zones.Add(id, (zone, 1));
            return zone;
        }
    }

    /// <summary>Call this once for each <see cref="Acquire"/> that returned a zone.</summary>
    public void Release(ZoneId id)
    {
        lock (_lock)
        {
            (LimitZone zone, int users) = _zones[id];
            if (users > 1)
            {
                _zones[id] = (zone, users - 1);
                return;
            }

            _zones.Remove(id);
            budget.Release(MemoryUse.Store, id.Bytes);
        }
    }
}
