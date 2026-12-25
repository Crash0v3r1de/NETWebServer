using NETWebServer.Cache;
using NETWebServer.Configuration;
using NETWebServer.Http;

namespace NETWebServer.Proxy;

/// <summary>The directives about the cache, for every protocol that carries whole responses.</summary>
internal partial class ProxyConfig
{
    private static readonly Dictionary<string, UseStale> StaleNames = new()
    {
        ["error"] = UseStale.Error,
        ["timeout"] = UseStale.Timeout,
        ["invalid_header"] = UseStale.InvalidHeader,
        ["updating"] = UseStale.Updating,
        ["http_500"] = UseStale.Http500,
        ["http_502"] = UseStale.Http502,
        ["http_503"] = UseStale.Http503,
        ["http_504"] = UseStale.Http504,
        ["http_403"] = UseStale.Http403,
        ["http_404"] = UseStale.Http404,
        ["http_429"] = UseStale.Http429,
        ["off"] = UseStale.None,
    };

    private string? _cache;
    private ConfigDirective? _cacheLine;
    private Action<string>? _cacheWarn;
    private string? _cacheKeyText;
    private ValueTemplate? _cacheKey;
    private Dictionary<int, long> _cacheValid = [];
    private int? _cacheMinUses;
    private UseStale? _cacheUseStale;
    private bool? _cacheLock;
    private TimeSpan? _cacheLockTimeout;
    private TimeSpan? _cacheLockAge;
    private List<ValueTemplate> _cacheBypass = [];
    private List<ValueTemplate> _cacheNoStore = [];
    private bool? _cacheBackground;
    private bool? _cacheRevalidate;
    private bool? _cacheConvertHead;
    private IgnoredHeaders? _cacheIgnored;

    private static IEnumerable<DirectiveSpec> Caching(string prefix) =>
    [
        new(prefix + "cache_path", ["http"], 2, 16, ZoneConfig.Add) { Repeatable = true },
        new(prefix + "cache", All, 1, 1, SetCache),
        new(prefix + "cache_key", All, 1, 1, SetCacheKey),
        new(prefix + "cache_valid", All, 1, 32, AddValid) { Repeatable = true },
        new(prefix + "cache_methods", All, 1, 3, CheckCacheMethods),
        new(prefix + "cache_min_uses", All, 1, 1, c => Of(c)._cacheMinUses = (int)c.Number(0, 1, 1_000_000)),
        new(prefix + "cache_use_stale", All, 1, 16, SetUseStale),
        new(prefix + "cache_lock", All, 1, 1, c => Of(c)._cacheLock = c.Flag(0)),
        new(prefix + "cache_lock_timeout", All, 1, 1, c => Of(c)._cacheLockTimeout = c.Time(0)),
        new(prefix + "cache_lock_age", All, 1, 1, c => Of(c)._cacheLockAge = Timeout(c)),
        new(prefix + "cache_bypass", All, 1, 32, c => AddConditions(c, Of(c)._cacheBypass)) { Repeatable = true },
        new(prefix + "no_cache", All, 1, 32, c => AddConditions(c, Of(c)._cacheNoStore)) { Repeatable = true },
        new(prefix + "cache_background_update", All, 1, 1, c => Of(c)._cacheBackground = c.Flag(0)),
        new(prefix + "cache_revalidate", All, 1, 1, c => Of(c)._cacheRevalidate = c.Flag(0)),
    ];

    private void InheritCache(ProxyConfig? from)
    {
        if (_cache is null)
        {
            _cache = from?._cache ?? "off";
            _cacheLine = from?._cacheLine;
            _cacheWarn = from?._cacheWarn;
        }

        _cacheKeyText ??= from?._cacheKeyText;
        _cacheKey ??= from?._cacheKey;
        _cacheValid = _cacheValid.Count > 0 || from is null ? _cacheValid : from._cacheValid;
        _cacheMinUses ??= from?._cacheMinUses ?? 1;
        _cacheUseStale ??= from?._cacheUseStale ?? UseStale.None;
        _cacheLock ??= from?._cacheLock ?? true;
        _cacheLockTimeout ??= from?._cacheLockTimeout ?? TimeSpan.FromSeconds(5);
        _cacheLockAge ??= from?._cacheLockAge ?? TimeSpan.FromSeconds(5);
        _cacheBypass = _cacheBypass.Count > 0 || from is null ? _cacheBypass : from._cacheBypass;
        _cacheNoStore = _cacheNoStore.Count > 0 || from is null ? _cacheNoStore : from._cacheNoStore;
        _cacheBackground ??= from?._cacheBackground ?? false;
        _cacheRevalidate ??= from?._cacheRevalidate ?? true;
        _cacheConvertHead ??= from?._cacheConvertHead ?? true;
        _cacheIgnored ??= from?._cacheIgnored ?? IgnoredHeaders.None;
    }

    private CacheSettings? BuildCache(ConfigScope scope, CacheSet caches, bool isApp, List<ConfigProblem> errors)
    {
        if (_cache is null or "off")
        {
            return null;
        }

        ConfigScope http = scope;
        while (http.Context != "http" && http.Outer is { } outer)
        {
            http = outer;
        }

        if (http.Get<ZoneConfig>().Find(_cache) is not { } zone)
        {
            errors.Add(new ConfigProblem(_cacheLine!.Location, $"there is no cache \"{_cache}\"; name it with \"proxy_cache_path\" and \"keys_zone\""));
            return null;
        }

        if (_method is not null && !_method.AsSpan().SequenceEqual("GET"u8))
        {
            errors.Add(new ConfigProblem(_cacheLine!.Location, "the answers to \"proxy_method\" cannot be cached unless it is \"GET\""));
            return null;
        }

        if (_cacheKeyText is { } key && !HasHost(key))
        {
            _cacheWarn!($"the key \"{key}\" does not contain \"$host\"; the server behind the proxy learns the name that a client asked for, and if it uses that in its answers, one client can put a wrong name into the cache for all");
        }

        const IgnoredHeaders Risky = IgnoredHeaders.SetCookie | IgnoredHeaders.CacheControl | IgnoredHeaders.Vary;
        if ((_cacheIgnored!.Value & Risky) != 0)
        {
            _cacheWarn!("ignoring Set-Cookie, Cache-Control or Vary can give one client the answer that was meant for another");
        }

        return new CacheSettings
        {
            Zone = caches.Find(zone),
            Key = _cacheKey,
            Valid = _cacheValid,
            MinUses = _cacheMinUses!.Value,
            UseStale = _cacheUseStale!.Value,
            Lock = _cacheLock!.Value,
            LockTimeoutMs = (long)_cacheLockTimeout!.Value.TotalMilliseconds,
            LockAgeMs = (long)_cacheLockAge!.Value.TotalMilliseconds,
            Bypass = [.. _cacheBypass],
            NoStore = [.. _cacheNoStore],
            BackgroundUpdate = _cacheBackground!.Value,
            Revalidate = _cacheRevalidate!.Value,

            // An application gets the method in a parameter that the configuration may change.
            ConvertHead = _cacheConvertHead!.Value && !isApp,
            Ignored = _cacheIgnored!.Value,
        };
    }

    private static bool HasHost(string key)
    {
        key = key.Replace("${", "$", StringComparison.Ordinal);
        return key.Contains("$host", StringComparison.Ordinal) || key.Contains("$http_host", StringComparison.Ordinal) || key.Contains("$server_name", StringComparison.Ordinal);
    }

    private static void SetCache(DirectiveContext c)
    {
        if (c.Arg(0).Contains('$', StringComparison.Ordinal))
        {
            c.Error(0, $"the name in \"{c.Directive.Name}\" cannot contain variables");
            return;
        }

        ProxyConfig settings = Of(c);
        settings._cache = c.Arg(0);
        settings._cacheLine = c.Directive;
        settings._cacheWarn = c.Warn;
    }

    private static void SetCacheKey(DirectiveContext c)
    {
        Of(c)._cacheKey = ValueTemplate.Compile(c, 0);
        Of(c)._cacheKeyText = c.Arg(0);
    }

    private static void AddValid(DirectiveContext c)
    {
        int last = c.ArgCount - 1;
        long seconds = (long)c.Time(last).TotalSeconds;
        Dictionary<int, long> all = Of(c)._cacheValid;
        if (last == 0)
        {
            foreach (int status in (int[])[200, 301, 302])
            {
                all[status] = seconds;
            }
        }

        for (int i = 0; i < last; i++)
        {
            if (c.Arg(i) == "any")
            {
                all[0] = seconds;
            }
            else
            {
                all[(int)c.Number(i, 100, 599)] = seconds;
            }
        }
    }

    private static void CheckCacheMethods(DirectiveContext c)
    {
        for (int i = 0; i < c.ArgCount; i++)
        {
            if (c.Arg(i) is not ("GET" or "HEAD"))
            {
                c.Error(i, "only the answers to GET and HEAD can be cached, because other requests change something or have a body that the key does not contain");
            }
        }
    }

    private static void SetUseStale(DirectiveContext c)
    {
        var all = UseStale.None;
        for (int i = 0; i < c.ArgCount; i++)
        {
            if (!StaleNames.TryGetValue(c.Arg(i), out UseStale one))
            {
                c.Error(i, $"unknown condition \"{c.Arg(i)}\"");
            }

            all |= one;
        }

        Of(c)._cacheUseStale = all;
    }

    private static void AddConditions(DirectiveContext c, List<ValueTemplate> all)
    {
        for (int i = 0; i < c.ArgCount; i++)
        {
            if (ValueTemplate.Compile(c, i) is { } value)
            {
                all.Add(value);
            }
        }
    }
}
