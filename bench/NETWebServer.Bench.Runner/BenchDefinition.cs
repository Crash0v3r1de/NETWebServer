using System.Security.Cryptography;
using System.Text;
using NETWebServer.Bench.Runner.Load;
using NETWebServer.Configuration;

namespace NETWebServer.Bench.Runner;

internal enum ScenarioKind
{
    /// <summary>The highest rate, then latency at fixed rates.</summary>
    Rate,

    /// <summary>Several requests sent at once on each connection.</summary>
    Pipeline,

    /// <summary>Normal traffic, first alone and then with idle connections, slow clients or an attack.</summary>
    Background,

    /// <summary>Two seconds of more traffic than the engine can handle, then recovery.</summary>
    Overload,

    /// <summary>A long run with mixed traffic.</summary>
    Soak,
}

/// <summary>Settings that a scenario takes from the <c>bench</c> block unless it sets its own.</summary>
internal sealed class RunSettings : IConfigSettings
{
    private TimeSpan? _warmup;
    private TimeSpan? _duration;
    private int? _repeat;
    private int? _connections;

    public TimeSpan Warmup { get => _warmup!.Value; set => _warmup = value; }

    public TimeSpan Duration { get => _duration!.Value; set => _duration = value; }

    public int Repeat { get => _repeat!.Value; set => _repeat = value; }

    public int Connections { get => _connections!.Value; set => _connections = value; }

    /// <summary>One set of runs for each value; 0 means all processors.</summary>
    public int[]? Processors { get; set; }

    /// <summary>Directives copied to every <c>subject.conf</c>.</summary>
    public Dictionary<string, string> Limits { get; } = new(StringComparer.Ordinal);

    public void InheritFrom(IConfigSettings? outer)
    {
        var from = outer as RunSettings;
        _warmup ??= from?._warmup ?? TimeSpan.FromSeconds(30);
        _duration ??= from?._duration ?? TimeSpan.FromSeconds(60);
        _repeat ??= from?._repeat ?? 10;
        _connections ??= from?._connections ?? 256;
        Processors ??= from?.Processors ?? [0];
        foreach ((string name, string value) in from?.Limits ?? [])
        {
            Limits.TryAdd(name, value);
        }
    }
}

/// <summary>The settings of one <c>scenario</c> block.</summary>
internal sealed class Scenario : IConfigSettings
{
    public string Name { get; set; } = "";

    public string Title { get; set; } = "";

    public ScenarioKind Kind { get; set; }

    public RunSettings Run { get; set; } = new();

    public List<RequestFile> Requests { get; } = [];

    /// <summary>Shares of each engine's own maximum, in percent.</summary>
    public int[] Rates { get; set; } = [];

    /// <summary>Shares of the lowest maximum of all engines, in percent.</summary>
    public int[] CommonRates { get; set; } = [];

    public int Pipeline { get; set; } = 1;

    public bool NewConnections { get; set; }

    public int BodyBytes { get; set; }

    public bool Chunked { get; set; }

    public BackgroundKind Background { get; set; }

    public int BackgroundCount { get; set; }

    /// <summary>Requests per second of normal traffic in background and soak scenarios.</summary>
    public int TrafficRate { get; set; }

    public int OverloadPercent { get; set; } = 150;

    public TimeSpan OverloadTime { get; set; } = TimeSpan.FromSeconds(2);

    public bool IsUpload => BodyBytes > 0;

    public void InheritFrom(IConfigSettings? outer)
    {
        // Everything a scenario can inherit is in RunSettings.
    }
}

internal sealed record SubjectChoice(string Name, bool Reference);

/// <summary>What to test, read from an nginx-style file such as <c>bench/bench.conf</c>.</summary>
internal sealed class BenchDefinition : IConfigSettings
{
    private const string Bench = "bench";
    private const string InScenario = "scenario";

    /// <summary>What a subject can be called. A second machine can start nothing else.</summary>
    private static readonly string[] KnownSubjects = ["own", "kestrel", "hybrid", "nginx", SubjectNames.KestrelAgain];

    private static readonly string[] InBench = [Bench];
    private static readonly string[] InScenarioOnly = [InScenario];
    private static readonly string[] InBoth = [Bench, InScenario];

    private static readonly DirectiveSpec[] Directives =
    [
        new(Bench, [ConfigBinder.Main], 0, 0, _ => { }) { Opens = Bench },
        new("warmup", InBoth, 1, 1, c => Run(c).Warmup = c.Time(0)),
        new("duration", InBoth, 1, 1, c => Run(c).Duration = c.Time(0)),
        new("repeat", InBoth, 1, 1, c => Run(c).Repeat = (int)c.Number(0, 1, 1000)),
        new("connections", InBoth, 1, 1, c => Run(c).Connections = (int)c.Number(0, 1, 60_000)),
        new("processors", InBoth, 1, 16, c => Run(c).Processors = [.. Enumerable.Range(0, c.ArgCount).Select(i => (int)c.Number(i, 0, 64))]),
        .. new[] { "request_header_max", "header_count_max", "header_timeout", "keepalive_timeout", "body_max", "connections_max", "backlog" }
            .Select(name => new DirectiveSpec(name, InBoth, 1, 1, c => Run(c).Limits[name] = c.Arg(0))),

        new("subject", InBench, 1, 2, AddSubject) { Repeatable = true },
        new("form", InBench, 1, 2, c => Of(c).Forms = [.. c.Directive.Args.Select((_, i) => OneOf(c, i, "bare", "integrated"))]),
        new("noise_limit", InBench, 1, 1, c => Of(c).NoiseLimit = Percent(c, 0, 100) / 100.0),
        new("latency_tool", InBench, 1, 1, c => Of(c).LatencyTool = OneOf(c, 0, "oha", "raw")),

        new(InScenario, InBench, 1, 1, c => c.Scope.Get<Scenario>().Name = Identifier(c)) { Opens = InScenario, Repeatable = true },
        new("title", InScenarioOnly, 1, 1, c => In(c).Title = c.Arg(0)),
        new("kind", InScenarioOnly, 1, 1, c => In(c).Kind = Choice<ScenarioKind>(c, 0)),
        new("request", InScenarioOnly, 1, 1, AddRequest) { Repeatable = true },
        new("rate", InScenarioOnly, 1, 8, c => In(c).Rates = Percents(c)),
        new("common_rate", InScenarioOnly, 1, 8, c => In(c).CommonRates = Percents(c)),
        new("pipeline", InScenarioOnly, 1, 1, c => In(c).Pipeline = (int)c.Number(0, 1, 100)),
        new("new_connections", InScenarioOnly, 1, 1, c => In(c).NewConnections = c.Flag(0)),
        new("body", InScenarioOnly, 1, 2, c =>
        {
            In(c).BodyBytes = (int)c.Size(0, 1, 64 << 20);
            In(c).Chunked = c.ArgCount == 2 && OneOf(c, 1, "chunked") == "chunked";
        }),
        new("background", InScenarioOnly, 2, 2, c =>
        {
            In(c).Background = Choice<BackgroundKind>(c, 0);
            In(c).BackgroundCount = (int)c.Number(1, 1, 60_000);
        }),
        new("traffic_rate", InScenarioOnly, 1, 1, c => In(c).TrafficRate = (int)c.Number(0, 1, 1_000_000)),
        new("overload", InScenarioOnly, 2, 2, c =>
        {
            In(c).OverloadPercent = Percent(c, 0, 1000);
            In(c).OverloadTime = c.Time(1);
        }),
    ];

    public List<SubjectChoice> Subjects { get; private set; } = [];

    public string[] Forms { get; private set; } = ["bare", "integrated"];

    /// <summary>The largest difference between Kestrel and itself that still allows a test.</summary>
    public double NoiseLimit { get; private set; } = 0.03;

    /// <summary>The tool for latency at a fixed rate. The other one checks it.</summary>
    public string LatencyTool { get; private set; } = "raw";

    public List<Scenario> Scenarios { get; } = [];

    /// <summary>A hash of the definition and its request files. Both machines must have the same one.</summary>
    public string Hash { get; private set; } = "";

    /// <summary>The text of the definition, for the results.</summary>
    public string Source { get; private set; } = "";

    /// <exception cref="ConfigException">The file cannot be used.</exception>
    public static BenchDefinition Load(string path)
    {
        ConfigDocument document = ConfigDocument.Load(path);
        ConfigResult result = new ConfigBinder(Directives).Bind(document);
        ConfigLocation top = new(path, 1, 1);
        if (!result.Ok)
        {
            throw new ConfigException(result.Errors[0]);
        }

        if (result.Root.Children is not [ConfigScope bench])
        {
            throw new ConfigException(top, "exactly one \"bench\" block is needed");
        }

        bench.Inherit<RunSettings>();
        BenchDefinition definition = bench.Get<BenchDefinition>();
        foreach (ConfigScope scope in bench.Children)
        {
            Scenario scenario = scope.Get<Scenario>();
            scenario.Run = scope.Get<RunSettings>();
            if (Check(scenario) is { } problem)
            {
                throw new ConfigException(scope.Directive!.Location, problem);
            }

            definition.Scenarios.Add(scenario);
        }

        if (definition.Scenarios.Count == 0 || definition.Subjects.Count == 0)
        {
            throw new ConfigException(top, "at least one subject and one scenario are needed");
        }

        if (definition.Scenarios.Select(s => s.Name).Distinct().Count() < definition.Scenarios.Count)
        {
            throw new ConfigException(top, "two scenarios have the same name");
        }

        // Line endings may differ between the two copies of the files.
        definition.Source = string.Concat(document.Files.Select(f => Encoding.UTF8.GetString(f.ToBytes()))).ReplaceLineEndings("\n");
        string requests = string.Concat(definition.Scenarios.SelectMany(s => s.Requests).Select(r => Encoding.ASCII.GetString(r.ToBytes("host"))));
        definition.Hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(definition.Source + requests)))[..16];
        return definition;
    }

    /// <summary>Replaces the subjects, for the --subjects option.</summary>
    public void UseOnly(IEnumerable<string> subjects)
    {
        Subjects = [.. subjects.Select(name => KnownSubjects.Contains(name)
            ? new SubjectChoice(name, name == "nginx")
            : throw new ArgumentException($"unknown subject \"{name}\"; known are {string.Join(", ", KnownSubjects)}", nameof(subjects)))];
    }

    public void InheritFrom(IConfigSettings? outer)
    {
        // There is only one "bench" block.
    }

    private static string? Check(Scenario s) =>
        s.Requests.Count == 0 ? "a scenario needs a \"request\""
        : s.Requests.Count > 1 && s.Kind != ScenarioKind.Soak ? "only a \"soak\" scenario can mix requests"
        : s.Kind == ScenarioKind.Background && s.Background == BackgroundKind.None ? "this kind of scenario needs \"background\""
        : s.Kind is ScenarioKind.Background or ScenarioKind.Soak && s.TrafficRate == 0 ? "this kind of scenario needs \"traffic_rate\""
        : s.IsUpload && !s.Requests.Exists(r => r.Method == "POST") ? "\"body\" needs a POST request"
        : null;

    private static RunSettings Run(DirectiveContext c) => c.Scope.Get<RunSettings>();

    private static BenchDefinition Of(DirectiveContext c) => c.Scope.Get<BenchDefinition>();

    private static Scenario In(DirectiveContext c) => c.Scope.Get<Scenario>();

    private static void AddSubject(DirectiveContext c)
    {
        string name = OneOf(c, 0, KnownSubjects);
        bool reference = c.ArgCount == 2 && OneOf(c, 1, "reference") == "reference";
        Of(c).Subjects.Add(new SubjectChoice(name, reference || name == "nginx"));
    }

    private static void AddRequest(DirectiveContext c)
    {
        string path = c.Document.ResolveConfigPath(c.Arg(0));
        try
        {
            In(c).Requests.Add(RequestFile.Load(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            c.Error(0, $"cannot use request file \"{c.Arg(0)}\": {e.Message}");
        }
    }

    /// <summary>Names become file names, so only safe characters are allowed.</summary>
    private static string Identifier(DirectiveContext c)
    {
        if (!c.Arg(0).All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_') || c.Arg(0) == "noise")
        {
            c.Error(0, $"\"{c.Arg(0)}\" is not a valid scenario name");
        }

        return c.Arg(0);
    }

    private static string OneOf(DirectiveContext c, int arg, params string[] values)
    {
        if (!values.Contains(c.Arg(arg)))
        {
            c.Error(arg, $"\"{c.Directive.Name}\" must be one of {string.Join(", ", values)}, not \"{c.Arg(arg)}\"");
        }

        return c.Arg(arg);
    }

    private static T Choice<T>(DirectiveContext c, int arg)
        where T : struct, Enum
    {
        foreach (T value in Enum.GetValues<T>())
        {
            if (Text(value) == c.Arg(arg))
            {
                return value;
            }
        }

        c.Error(arg, $"\"{c.Directive.Name}\" must be one of {string.Join(", ", Enum.GetValues<T>().Select(Text))}");
        return default;

        // SlowHeaders is written slow_headers.
        static string Text(T value) => string.Concat(value.ToString().Select((ch, i) => char.IsUpper(ch) ? (i > 0 ? "_" : "") + char.ToLowerInvariant(ch) : $"{ch}"));
    }

    private static int[] Percents(DirectiveContext c) => [.. Enumerable.Range(0, c.ArgCount).Select(i => Percent(c, i, 100))];

    private static int Percent(DirectiveContext c, int arg, int max)
    {
        if (c.Arg(arg) is [.. string digits, '%'] && ConfigValue.TryParseDigits(digits, out long value) && value >= 1 && value <= max)
        {
            return (int)value;
        }

        c.Error(arg, $"\"{c.Directive.Name}\" needs a percentage from 1% to {max}%, not \"{c.Arg(arg)}\"");
        return 1;
    }
}
