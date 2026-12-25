using System.Buffers;
using NETWebServer.Configuration;

namespace NETWebServer.Php.Contracts;

/// <summary>The global <c>php_mode</c>.</summary>
public sealed class PhpModeSettings : IConfigSettings
{
    public PhpMode Mode { get; private set; }

    public void InheritFrom(IConfigSettings? outer)
    {
    }

    internal static void Set(DirectiveContext c) => c.Scope.Get<PhpModeSettings>().Mode = Read(c);

    internal static PhpMode Read(DirectiveContext c)
    {
        switch (c.Arg(0))
        {
            case "standalone":
                return PhpMode.Standalone;
            case "managed":
                return PhpMode.Managed;
            case "development":
                c.Warn("\"development\" runs PHP under the account of the web server, so every script can read its keys and change its files; never use it for a site that others can reach");
                return PhpMode.Development;
            default:
                c.Error(0, $"\"{c.Directive.Name}\" must be \"standalone\", \"managed\" or \"development\", not \"{c.Arg(0)}\"");
                return PhpMode.Standalone;
        }
    }
}

/// <summary>The directives inside <c>php_pool</c>.</summary>
public sealed class PhpPoolSettings : IConfigSettings
{
    public const string Block = "php_pool";

    private const int MaxWorkers = 200;
    private const long Megabyte = 1024 * 1024;
    private static readonly string[] Inside = [Block];
    private static readonly SearchValues<char> NotInValue = SearchValues.Create("\"\r\n\0");

    private readonly List<KeyValuePair<string, string>> _values = [];
    private PhpMode? _mode;
    private string? _server;
    private string? _binary;
    private string? _ini;
    private string? _account;
    private string? _data;
    private string? _sockets;
    private int? _workers;
    private int _maxRequests = 500;
    private long _memory = 256 * Megabyte;
    private int _queue = 200;
    private TimeSpan _queueTimeout = TimeSpan.FromSeconds(30);

    public static IReadOnlyList<DirectiveSpec> Directives { get; } =
    [
        new("php_mode", [ConfigBinder.Main], 1, 1, PhpModeSettings.Set),
        new(Block, [ConfigBinder.Main], 1, 1, CheckName) { Opens = Block, Repeatable = true },
        new("mode", Inside, 1, 1, c => Of(c)._mode = PhpModeSettings.Read(c)),
        new("server", Inside, 1, 1, c => Of(c)._server = c.Arg(0)),
        new("binary", Inside, 1, 1, c => Of(c)._binary = AbsolutePath(c)),
        new("ini", Inside, 1, 1, c => Of(c)._ini = AbsolutePath(c)),
        new("php_value", Inside, 2, 2, AddValue) { Repeatable = true },
        new("workers", Inside, 1, 1, c => Of(c)._workers = (int)c.Number(0, 1, MaxWorkers)),
        new("max_requests", Inside, 1, 1, c => Of(c)._maxRequests = (int)c.Number(0, 1, 1_000_000)),
        new("memory_limit", Inside, 1, 1, c => Of(c)._memory = c.Size(0, 8 * Megabyte, 64 * 1024 * Megabyte)),
        new("queue", Inside, 1, 2, SetQueue),
        new("account", Inside, 1, 1, c => Of(c)._account = c.Arg(0)),
        new("data", Inside, 1, 1, c => Of(c)._data = c.Document.ResolvePath(c.Arg(0))),
        new("sockets", Inside, 1, 1, c => Of(c)._sockets = c.Document.ResolvePath(c.Arg(0))),
    ];

    public void InheritFrom(IConfigSettings? outer)
    {
    }

    internal PhpPool Build(ConfigDirective directive, PhpMode global, PhpMode? forced, ConfigDocument document, List<ConfigProblem> errors)
    {
        string name = directive.Arg(0);
        PhpMode mode = forced ?? _mode ?? global;
        if (mode == PhpMode.Standalone && _server is null)
        {
            errors.Add(new ConfigProblem(directive.Location, $"php_pool \"{name}\" needs \"server\", or \"php_mode managed\""));
        }

        // The account of the pool can read this file, and must not see anything else of the configuration.
        if (mode == PhpMode.Managed && Path.GetFileName(directive.Location.File) != $"{name}.conf")
        {
            errors.Add(new ConfigProblem(directive.Location, $"a managed php_pool needs a file of its own, \"php/{name}.conf\", because its account can read that file"));
        }

        return new PhpPool(name, mode, directive.Location)
        {
            Server = _server,
            Binary = _binary,
            Ini = _ini,
            Values = _values,
            Workers = _workers ?? Math.Clamp(Environment.ProcessorCount * 2, 4, 32),
            MaxRequests = _maxRequests,
            MemoryLimit = _memory,
            Queue = _queue,
            QueueTimeout = _queueTimeout,
            OwnAccount = _account,
            Data = _data ?? document.ResolvePath(Path.Combine("php", name)),
            SocketFolder = _sockets ?? $"/run/netwebserver-php/{name}",
        };
    }

    private static PhpPoolSettings Of(DirectiveContext c) => c.Scope.Get<PhpPoolSettings>();

    private static void CheckName(DirectiveContext c)
    {
        if (!PhpPool.IsName(c.Arg(0)))
        {
            c.Error(0, $"\"{c.Arg(0)}\" cannot name a php_pool; use up to {PhpPool.MaxNameLength} of a-z, 0-9 and \"-\", and start with a letter");
        }
    }

    private static string AbsolutePath(DirectiveContext c)
    {
        string path = c.Arg(0);
        if (!Path.IsPathFullyQualified(path) || path.Contains('"', StringComparison.Ordinal))
        {
            // The folder that a relative path starts from differs between the web server and the pool.
            c.Error(0, $"\"{c.Directive.Name}\" needs an absolute path, not \"{path}\"");
            return path;
        }

        return Path.GetFullPath(path);
    }

    private static void AddValue(DirectiveContext c)
    {
        string name = c.Arg(0);
        string value = c.Arg(1);
        if (name.Length == 0 || !name.All(l => char.IsAsciiLetterOrDigit(l) || l is '_' or '.'))
        {
            c.Error(0, $"\"{name}\" is not the name of a PHP setting");
        }
        else if (name is "memory_limit" or "cgi.fix_pathinfo" or "fastcgi.impersonate" or "cgi.force_redirect" or "security.limit_extensions")
        {
            c.Error(0, name == "memory_limit" ? "use \"memory_limit\" of the pool instead" : $"\"{name}\" cannot be changed, because the safety of the pool depends on it");
        }
        else if (value.AsSpan().ContainsAny(NotInValue) || value.EndsWith('\\') || value.Contains("${", StringComparison.Ordinal))
        {
            c.Error(1, $"the value of \"{name}\" cannot have quotation marks, line breaks or \"${{\", or end with a backslash");
        }

        List<KeyValuePair<string, string>> values = Of(c)._values;
        values.RemoveAll(v => v.Key == name);
        values.Add(new(name, value));
    }

    private static void SetQueue(DirectiveContext c)
    {
        Of(c)._queue = (int)c.Number(0, 0, 100_000);
        if (c.ArgCount == 2)
        {
            const string Option = "timeout=";
            if (c.Arg(1).StartsWith(Option, StringComparison.Ordinal) && ConfigValue.TryParseTime(c.Arg(1)[Option.Length..], out TimeSpan time) && time > TimeSpan.Zero)
            {
                Of(c)._queueTimeout = time;
            }
            else
            {
                c.Error(1, $"invalid parameter \"{c.Arg(1)}\"");
            }
        }
    }
}
