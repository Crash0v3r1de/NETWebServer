using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Security.Cryptography;
using System.Text;
using NETWebServer.Bench.Report;
using NETWebServer.Bench.Runner.Load;
using NETWebServer.Bench.Runner.Remote;
using NETWebServer.Bench.Runner.Subjects;

namespace NETWebServer.Bench.Runner;

/// <summary>What the load side does with a connected subject host: check, estimate or run.</summary>
internal sealed class Session(Options options, Layout layout, BenchDefinition definition, ISubjectHost host, Privacy privacy, LinkSpeed? speed)
{
    /// <summary>10 MB responses need a fast network to say anything about the engine.</summary>
    private const double UsefulLinkBits = 9e9;

    /// <summary>Open files of a program besides its test connections.</summary>
    private const int SpareFiles = 500;

    /// <summary>The fewest repeats that show how much a machine varies.</summary>
    private const int NoiseRepeats = 3;

    private readonly ExternalTools _tools = new(layout.Tools, layout.Work);
    private readonly bool _sameMachine = host.IsLocal;

    private string[] _filtered = [];

    public async Task<int> RunAsync(CancellationToken stop)
    {
        if (options.Estimate)
        {
            TimeSpan time = Step.Estimate(definition, CandidateCount);
            Console.WriteLine($"Expected time: about {(int)time.TotalHours} h {time.Minutes} min on this operating system, at the most if no step is repeated.");
            return 0;
        }

        _filtered = await FindFiltersAsync(stop);
        if (_filtered.Length > 0)
        {
            Console.WriteLine($"\nWARNING: HTTP traffic is filtered: {string.Join(", ", _filtered)}.\n{RunInfo.FilterWarning}\n");
        }

        return options.Check ? await CheckAsync(stop)
            : options.Security ? await CheckSecurityAsync(stop)
            : await MeasureAsync(stop);
    }

    /// <summary>The places where software rewrites HTTP.</summary>
    private async Task<string[]> FindFiltersAsync(CancellationToken stop) =>
    [
        .. await host.IsHttpFilteredAsync(stop) ? [_sameMachine ? "on this machine" : "on the server machine"] : Array.Empty<string>(),
        .. !_sameMachine && await FilterProbe.IsFilteredHereAsync(stop) ? ["on the load machine"] : Array.Empty<string>(),
        .. speed is { HttpFiltered: true } ? ["between the two roles"] : Array.Empty<string>(),
    ];

    private int CandidateCount(Scenario scenario) => scenario.Run.Processors!.Length * definition.Subjects.Where(s => host.Available.Contains(s.Name))
        .Sum(s => s.Name == SubjectNames.Nginx ? (scenario.IsUpload ? 0 : 1) : definition.Forms.Length);

    private async Task<int> CheckAsync(CancellationToken stop)
    {
        var problems = new List<string>();
        Console.WriteLine($"\nVersion: {MachineInfo.Version}, definition {definition.Hash}, the same on both sides.");
        Console.WriteLine($"\nServer machine:\n{host.Environment}\n\nLoad machine:\n{MachineInfo.Describe()}\n");
        Console.WriteLine($"Subjects: {string.Join(", ", host.Available)}");
        foreach (string missing in definition.Subjects.Select(s => s.Name).Where(s => !host.Available.Contains(s)))
        {
            Console.WriteLine($"Note: {missing} is not available and will be left out.");
        }

        if (!_tools.HasBombardier)
        {
            problems.Add("load tool missing: bombardier. The highest rate has no second tool to check it");
        }

        if (!_tools.HasOha)
        {
            Console.WriteLine("Note: the load tool oha is missing. The built-in client does its work or checks the other tool; latency at a fixed rate has no second tool.");
        }

        int files = definition.Scenarios.Max(s => s.BackgroundCount + s.Run.Connections) + SpareFiles;
        string serverText = host.Environment;
        problems.AddRange(MachineInfo.FindProblems(serverText, files).Select(p => $"server machine: {p}"));
        problems.AddRange(MachineInfo.FindProblems(MachineInfo.Describe(), files).Select(p => $"load machine: {p}"));

        if (_sameMachine)
        {
            problems.Add("both roles run on one machine: good for development, not valid for decisions");
        }

        if (speed is not null)
        {
            Console.WriteLine($"Network: {Gigabits(speed.ToLoadMachine)} from server to load machine, {Gigabits(speed.ToServer)} the other way.");
            if (speed.Slowest < UsefulLinkBits)
            {
                problems.Add($"the network reaches only {Gigabits(speed.Slowest)}; large responses will be limited by it. Check the port, cable and network card");
            }
        }

        // The measurements of a check are kept, so that the check can be sent if it fails.
        RunFolder folder = CreateFolder("check");
        Experiment experiment = NewExperiment(folder);
        double noise = await experiment.MeasureNoiseAsync(NoiseRepeats, stop);
        await experiment.MeasurePaceAsync(stop);
        double busiest = folder.Records.Max(r => r.Metrics.GetValueOrDefault("load_cpu_share"));
        Console.WriteLine($"\nLoad tool, busiest: {busiest.ToString("P0", CultureInfo.InvariantCulture)} (limit {MachineLoad.Limit.ToString("P0", CultureInfo.InvariantCulture)})");
        Console.WriteLine($"Noise, Kestrel against itself: {noise.ToString("P1", CultureInfo.InvariantCulture)} (limit {definition.NoiseLimit.ToString("P1", CultureInfo.InvariantCulture)})");
        if (noise > definition.NoiseLimit)
        {
            problems.Add("too much noise: close other programs, check power settings and try again");
        }

        problems.AddRange(folder.Records.Where(r => r.Invalid is not null).Select(r => r.Invalid!).Distinct());
        string result = problems.Count == 0 ? "READY. The full run can start." : "NOT READY:\n" + string.Join("\n", problems.Select(p => $"- {p}"));
        folder.SetInfo(folder.Info with { Notes = problems });
        Console.WriteLine($"\n{result}\nDetails: {folder.Path}");
        return problems.Count == 0 ? 0 : 1;
    }

    private async Task<int> CheckSecurityAsync(CancellationToken stop)
    {
        if (_filtered.Length > 0)
        {
            Console.Error.WriteLine("The check was not done: a filter changes malformed requests before they reach the engine.");
            return 1;
        }

        RunFolder folder = CreateFolder("security");
        await NewExperiment(folder).CheckSecurityAsync(stop);
        Console.WriteLine($"Details: {folder.Path}");
        return folder.Security.Any(r => r.Outcome != SecurityOutcome.Pass) ? 1 : 0;
    }

    private async Task<int> MeasureAsync(CancellationToken stop)
    {
        RunFolder folder = (options.Quick ? null : FindUnfinished()) ?? CreateFolder(options.Quick ? "quick" : "");
        Console.WriteLine($"Results: {folder.Path}");
        Experiment experiment = NewExperiment(folder);

        if (_filtered.Length == 0)
        {
            await experiment.CheckSecurityAsync(stop);
        }
        else
        {
            const string Skipped = "The check with malformed requests was not done, because a filter changes them on the way.";
            folder.SetInfo(folder.Info with { Notes = [.. folder.Info.Notes.Where(n => n != Skipped), Skipped] });
        }

        // Quick runs are never used for decisions, so they skip the noise check unless Kestrel is tested twice anyway.
        if (!options.Quick && !folder.Info.NoiseIgnored)
        {
            double noise = await experiment.MeasureNoiseAsync(Math.Max(NoiseRepeats, definition.Scenarios[0].Run.Repeat), stop);
            string text = $"Noise, Kestrel against itself: {noise.ToString("P1", CultureInfo.InvariantCulture)} (limit {definition.NoiseLimit.ToString("P1", CultureInfo.InvariantCulture)}).";
            Console.WriteLine(text);
            if (noise > definition.NoiseLimit && !options.IgnoreNoise)
            {
                Console.Error.WriteLine("The machine is not ready. Close other programs and check power settings, then start a new run.");
                Finish(folder, [text, "The run was stopped because of the noise."]);
                return 1;
            }

            folder.SetInfo(folder.Info with { NoiseIgnored = noise > definition.NoiseLimit, Notes = [.. folder.Info.Notes, text] });
        }

        await experiment.RunAsync(stop);
        Finish(folder, []);
        return folder.FindProblems().Count == 0 ? 0 : 1;
    }

    private void Finish(RunFolder folder, IReadOnlyList<string> notes)
    {
        folder.SetInfo(folder.Info with { FinishedUtc = DateTime.UtcNow, Notes = [.. folder.Info.Notes, .. notes] });
        ReportWriter.Write(folder);
        IReadOnlyList<string> problems = folder.FindProblems();
        string name = $"netwebserver-g1-{host.Os}{(options.Quick ? "-quick" : "")}{(problems.Count > 0 ? "-incomplete" : "")}.zip";
        string archive = Path.Combine(layout.Results, name);
        RunFolder.Pack(folder.Path, archive);
        Console.WriteLine($"\nReport: {Path.Combine(folder.Path, "report.html")}");
        Console.WriteLine($"To hand over: {archive}");
        Console.WriteLine(problems.Count == 0 ? "The file is complete." : "The file is NOT complete, but still useful:\n- " + string.Join("\n- ", problems));
    }

    private Experiment NewExperiment(RunFolder folder) => new(definition, host, _tools, folder, privacy, _sameMachine ? 0 : speed?.Slowest ?? 0);

    /// <summary>An earlier run of exactly the same test that was interrupted.</summary>
    private RunFolder? FindUnfinished()
    {
        if (!Directory.Exists(layout.Results))
        {
            return null;
        }

        string fingerprint = Fingerprint();
        foreach (string path in Directory.EnumerateDirectories(layout.Results).OrderDescending(StringComparer.Ordinal))
        {
            if (File.Exists(Path.Combine(path, RunFolder.RunFile)) && RunFolder.Open(path) is { Info: { FinishedUtc: null } info } folder
                && info.Fingerprint == fingerprint)
            {
                Console.WriteLine($"Continuing an interrupted run with {folder.Records.Count} results.");
                return folder;
            }
        }

        return null;
    }

    private RunFolder CreateFolder(string suffix)
    {
        string commit = MachineInfo.Version[(MachineInfo.Version.IndexOf('+', StringComparison.Ordinal) + 1)..];
        string name = $"{DateTime.Now:yyyy-MM-dd}-{commit}-{host.Os}{(suffix.Length > 0 ? "-" + suffix : "")}";
        string path = Path.Combine(layout.Results, name);
        for (int i = 2; Directory.Exists(path); i++)
        {
            path = Path.Combine(layout.Results, $"{name}-{i}");
        }

        int seed = RandomNumberGenerator.GetInt32(1, 1_000_000);
        RunFolder folder = RunFolder.Create(path, new RunInfo
        {
            Version = MachineInfo.Version,
            ServerOs = host.Os,
            Quick = options.Quick,
            SameMachine = _sameMachine,
            HttpFiltered = _filtered,
            Seed = seed,

            // A check is never continued as a run.
            Fingerprint = suffix is "" or "quick" ? Fingerprint() : suffix,
            StartedUtc = DateTime.UtcNow,
            Scenarios = [.. definition.Scenarios.Select(s => new ScenarioInfo(s.Name, s.Title))],
        });
        folder.Write("config/bench.conf", definition.Source);
        folder.Write(RunFolder.EnvironmentFile, privacy.Clean(
            $"""
            Version: {MachineInfo.Version}
            Definition: {definition.Hash}
            Started (UTC): {DateTime.UtcNow:yyyy-MM-dd HH:mm}
            Order of subjects from seed: {seed}
            Load and server on one machine: {(_sameMachine ? "yes" : "no")}
            Measured network speed: {(speed is null ? "not measured" : $"{Gigabits(speed.ToLoadMachine)} to the load machine, {Gigabits(speed.ToServer)} to the server")}
            HTTP traffic is filtered: {(_filtered.Length == 0 ? "no" : "yes, " + string.Join(", ", _filtered))}
            Load tools: {ToolVersion(LoadResult.Oha)}; {ToolVersion(LoadResult.Bombardier)}; raw (built in)
            Subjects: {string.Join(", ", host.Available)}
            Garbage collector of every program here, from one build setting: {(GCSettings.IsServerGC ? "server" : "workstation")}
            Settings of each subject, such as limits and backlog: see config/

            Server machine
            {host.Environment}

            Load machine
            {MachineInfo.Describe()}

            """));
        return folder;
    }

    private string Fingerprint()
    {
        string subjects = string.Join(',', definition.Subjects.Select(s => s.Name));
        string text = $"{MachineInfo.Version}|{definition.Hash}|{subjects}|{host.Os}|{_sameMachine}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }

    private string ToolVersion(string name)
    {
        string path = Path.Combine(layout.Tools, OperatingSystem.IsWindows() ? name + ".exe" : name);
        if (!File.Exists(path))
        {
            return $"{name} missing";
        }

        using Process process = Process.Start(new ProcessStartInfo(path, "--version") { RedirectStandardOutput = true, RedirectStandardError = true })!;
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return output.Split('\n')[0].Trim();
    }

    private static string Gigabits(double bits) => (bits / 1e9).ToString("F1", CultureInfo.InvariantCulture) + " Gbit/s";
}
