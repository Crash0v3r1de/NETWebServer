using NETWebServer.Cache;
using NETWebServer.Configuration;

namespace NETWebServer.Proxy;

/// <summary>The caches of the <c>http</c> block, from <c>proxy_cache_path</c> and its relatives.</summary>
internal sealed class ZoneConfig : IConfigSettings
{
    private const long DefaultMemoryBytes = 32 << 20;

    private readonly Dictionary<string, ZoneOptions> _zones = [];

    public void InheritFrom(IConfigSettings? outer)
    {
    }

    public ZoneOptions? Find(string name) => _zones.GetValueOrDefault(name);

    public static void Add(DirectiveContext c)
    {
        var options = new ZoneOptions("", Path.TrimEndingDirectorySeparator(c.Document.ResolvePath(c.Arg(0)))) { MemoryBytes = DefaultMemoryBytes };
        for (int i = 1; i < c.ArgCount; i++)
        {
            string text = c.Arg(i);
            int split = text.IndexOf('=', StringComparison.Ordinal);
            string name = split < 0 ? text : text[..split];
            string value = split < 0 ? "" : text[(split + 1)..];
            bool isSize = ConfigValue.TryParseSize(value, out long size);
            bool isTime = ConfigValue.TryParseTime(value, out TimeSpan time);
            bool ok = true;
            switch (name)
            {
                case "levels":
                    options = options with { Levels = value };
                    ok = ZoneOptions.IsLevels(value);
                    break;
                case "keys_zone":
                    int colon = value.IndexOf(':', StringComparison.Ordinal);
                    ok = colon > 0 && ConfigValue.TryParseSize(value[(colon + 1)..], out size) && size >= 64 * 1024 && size <= 1L << 40;
                    options = options with { Name = colon > 0 ? value[..colon] : value, IndexBytes = ok ? size : options.IndexBytes };
                    break;
                case "memory":
                    options = options with { MemoryBytes = size };
                    ok = isSize;
                    break;
                case "inactive":
                    options = options with { InactiveSeconds = Math.Max((long)time.TotalSeconds, 1) };
                    ok = isTime && time > TimeSpan.Zero && time <= TimeSpan.FromDays(3650);
                    break;
                case "max_size":
                    options = options with { MaxBytes = size };
                    ok = isSize;
                    break;
                case "min_free":
                    options = options with { MinFreeBytes = size };
                    ok = isSize;
                    break;
                case "use_temp_path":
                    // Unfinished files are always next to the finished ones, so that renaming them is a single step.
                    ok = value is "on" or "off";
                    break;
                case "loader_files" or "loader_sleep" or "loader_threshold" or "manager_files" or "manager_sleep" or "manager_threshold":
                    // This work never keeps requests waiting here.
                    break;
                default:
                    c.Error(i, $"unknown parameter \"{text}\"");
                    continue;
            }

            if (!ok)
            {
                c.Error(i, $"invalid parameter \"{text}\"");
            }
        }

        Dictionary<string, ZoneOptions> all = c.Scope.Get<ZoneConfig>()._zones;
        if (options.Name.Length == 0)
        {
            c.Error($"\"{c.Directive.Name}\" needs \"keys_zone=name:size\"");
        }
        else if (all.Values.Any(z => string.Equals(z.Folder, options.Folder, StringComparison.OrdinalIgnoreCase)))
        {
            c.Error(0, $"the folder \"{options.Folder}\" belongs to another cache already");
        }
        else if (!all.TryAdd(options.Name, options))
        {
            c.Error($"there is a cache \"{options.Name}\" already");
        }
        else if (options.MaxBytes == 0)
        {
            c.Warn($"without \"max_size\" the cache \"{options.Name}\" can fill the disk");
        }
    }
}
