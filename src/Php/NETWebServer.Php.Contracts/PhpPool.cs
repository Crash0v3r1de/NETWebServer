using NETWebServer.Configuration;

namespace NETWebServer.Php.Contracts;

/// <summary>Who runs PHP.</summary>
public enum PhpMode
{
    /// <summary>Somebody else. The web server only connects to it.</summary>
    Standalone,

    /// <summary>A service of its own, set up with the scripts in <c>tools</c>.</summary>
    Managed,

    /// <summary><c>netwebserver-php-host --dev</c> in a terminal, under the same account as the web server.</summary>
    Development,
}

/// <summary>One checked <c>php_pool</c> block.</summary>
public sealed record PhpPool(string Name, PhpMode Mode, ConfigLocation Location)
{
    /// <summary>The longest name. Linux allows 32 characters for a user, and most are taken by the prefix.</summary>
    public const int MaxNameLength = 15;

    /// <summary>The address of PHP that somebody else runs.</summary>
    public string? Server { get; init; }

    /// <summary>The program, or null to look for it.</summary>
    public string? Binary { get; init; }

    /// <summary>A <c>php.ini</c> to use instead of PHP's own.</summary>
    public string? Ini { get; init; }

    /// <summary>Settings for PHP, in addition to the <c>php.ini</c>.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Values { get; init; } = [];

    /// <summary>How many requests run at the same time.</summary>
    public int Workers { get; init; }

    /// <summary>A worker is replaced after this many requests.</summary>
    public int MaxRequests { get; init; }

    /// <summary>For one script, in bytes.</summary>
    public long MemoryLimit { get; init; }

    /// <summary>How many requests may wait for a worker.</summary>
    public int Queue { get; init; }

    public TimeSpan QueueTimeout { get; init; }

    /// <summary>The account, if it is not the usual one.</summary>
    public string? OwnAccount { get; init; }

    /// <summary>The folder for sessions, temporary files and the log.</summary>
    public string Data { get; init; } = "";

    /// <summary>The folder with the sockets. Linux only.</summary>
    public string SocketFolder { get; init; } = "";

    /// <summary>The account that the pool runs as.</summary>
    public string Account => OwnAccount ?? (OperatingSystem.IsWindows() ? $@"NT SERVICE\{Service}" : $"netwebserver-php-{Name}");

    /// <summary>The service that runs the pool.</summary>
    public string Service => OperatingSystem.IsWindows() ? $"NETWebServerPhp-{Name}" : $"netwebserver-php@{Name}.service";

    /// <summary>The pipe for requests, without <c>\\.\pipe\</c>.</summary>
    public string Pipe => $"netwebserver-php-{Name}";

    /// <summary>The pipe for <see cref="PoolStatus"/>.</summary>
    public string StatusPipe => $"{Pipe}-status";

    /// <summary>The socket for requests.</summary>
    public string Socket => Path.Combine(SocketFolder, "php.sock");

    /// <summary>The socket for <see cref="PoolStatus"/>.</summary>
    public string StatusSocket => Path.Combine(SocketFolder, "status.sock");

    /// <summary>The service account of the web server, which is the only one that may connect.</summary>
    public const string WebServerService = "NETWebServer";

    /// <summary>Whether a text can name a pool. The name becomes part of accounts, services and paths.</summary>
    public static bool IsName(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Length is > 0 and <= MaxNameLength && char.IsAsciiLetterLower(text[0])
            && text.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');
    }

    /// <summary>
    /// Reads every pool of a configuration. Adds what is wrong to <paramref name="errors"/>.
    /// </summary>
    /// <param name="root">The configuration.</param>
    /// <param name="document">Where relative paths start.</param>
    /// <param name="errors">Gets the problems.</param>
    /// <param name="forced">The mode, whatever the configuration says.</param>
    public static IReadOnlyDictionary<string, PhpPool> ReadAll(ConfigScope root, ConfigDocument document, List<ConfigProblem> errors, PhpMode? forced = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(errors);
        var pools = new Dictionary<string, PhpPool>(StringComparer.Ordinal);
        PhpMode mode = root.Get<PhpModeSettings>().Mode;
        foreach (ConfigScope scope in root.Children.Where(s => s.Context == PhpPoolSettings.Block))
        {
            PhpPool pool = scope.Get<PhpPoolSettings>().Build(scope.Directive!, mode, forced, document, errors);
            if (!pools.TryAdd(pool.Name, pool))
            {
                errors.Add(new ConfigProblem(pool.Location, $"php_pool \"{pool.Name}\" exists already"));
            }
        }

        return pools;
    }
}
