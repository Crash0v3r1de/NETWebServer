using System.Globalization;
using System.Net;
using System.Net.Sockets;
using NETWebServer.Bench.Common;
using NETWebServer.Bench.Report;
using NETWebServer.Bench.Runner.Load;
using NETWebServer.Bench.Runner.Subjects;

namespace NETWebServer.Bench.Runner;

/// <summary>Runs the scenarios of a definition against the subjects and stores every result.</summary>
internal sealed class Experiment(
    BenchDefinition definition, ISubjectHost host, ExternalTools tools, RunFolder folder, Privacy privacy, double linkBits)
{
    /// <summary>The highest p99 that counts as a rate the engine can handle.</summary>
    private const double P99LimitMs = 10;

    /// <summary>A step is tried again once when the test itself, not the engine, went wrong.</summary>
    private const int Attempts = 2;

    /// <summary>Requests need part of the link too, and other traffic is never quite zero.</summary>
    private const double TargetLinkShare = 0.65;

    private readonly HashSet<(string Scenario, Candidate Candidate)> _leftOut = [];

    public async Task RunAsync(CancellationToken stop)
    {
        int index = 0;
        foreach (Scenario scenario in definition.Scenarios)
        {
            foreach (int processors in scenario.Run.Processors!)
            {
                List<Candidate> candidates = [.. Candidates(processors)];
                Console.WriteLine($"\n{scenario.Name}: {scenario.Title}");
                var maximum = new Dictionary<Candidate, double>();
                if (Step.NeedsMaximum(scenario))
                {
                    foreach (Candidate candidate in Shuffled(candidates, index++))
                    {
                        await GuardedAsync(scenario, candidate, async () => maximum[candidate] = await FindMaximumAsync(scenario, candidate, stop), stop);
                    }
                }

                for (int repeat = 1; repeat <= scenario.Run.Repeat; repeat++)
                {
                    foreach (Candidate candidate in Shuffled(candidates, index++))
                    {
                        if (_leftOut.Contains((scenario.Name, candidate)) || (Step.NeedsMaximum(scenario) && !maximum.ContainsKey(candidate)))
                        {
                            continue;
                        }

                        double common = maximum.Where(m => m.Key.Form == candidate.Form && m.Key.Subject != SubjectNames.Nginx)
                            .Select(m => m.Value).DefaultIfEmpty(maximum.GetValueOrDefault(candidate)).Min();
                        await GuardedAsync(scenario, candidate, () => RepeatAsync(scenario, candidate, repeat, maximum.GetValueOrDefault(candidate), common, stop), stop);
                    }
                }
            }
        }
    }

    /// <summary>Sends malformed requests to every subject. Must not be used where HTTP traffic is filtered.</summary>
    public async Task CheckSecurityAsync(CancellationToken stop)
    {
        Scenario scenario = definition.Scenarios[0];
        Console.WriteLine("\nsecurity: requests that must be refused");
        foreach (Candidate candidate in Candidates(scenario.Run.Processors![0]))
        {
            string file = $"security/parsing-{candidate.Subject}-{candidate.Form}.csv";
            if (candidate.Subject == SubjectNames.KestrelAgain || folder.Read(file) is not null)
            {
                continue;
            }

            await GuardedAsync(scenario, candidate, async () =>
            {
                await using Trial trial = await StartAsync(scenario, candidate, stop);
                IReadOnlyList<SecurityResult> results = await SecurityCheck.RunAsync(host, trial.Server, candidate, stop);
                folder.Write(file, SecurityResult.Header + "\n" + string.Concat(results.Select(r => r.ToCsv())));
                Console.WriteLine($"  {candidate}: {results.Count(r => r.Outcome == SecurityOutcome.Pass)} of {results.Count} as required");
                foreach (SecurityResult r in results.Where(r => r.Outcome != SecurityOutcome.Pass))
                {
                    Console.WriteLine($"    {r.Outcome.ToString().ToUpperInvariant()}: {r.Case} ({r.Detail})");
                }
            }, stop);
        }
    }

    /// <summary>Compares Kestrel with itself. Returns the difference as a share, for the first scenario with fixed rates.</summary>
    public async Task<double> MeasureNoiseAsync(int repeats, CancellationToken stop)
    {
        Scenario like = definition.Scenarios.Find(s => s.Name == Decision.MainScenario) ?? definition.Scenarios[0];
        Console.WriteLine("\nnoise: Kestrel against itself");
        var rates = new Dictionary<string, List<double>> { ["kestrel"] = [], [SubjectNames.KestrelAgain] = [] };
        for (int repeat = 1; repeat <= repeats; repeat++)
        {
            // The order alternates, so that a machine that slowly gets warmer affects both equally.
            foreach (string subject in repeat % 2 == 0 ? rates.Keys : rates.Keys.Reverse())
            {
                var candidate = new Candidate(subject, "bare", like.Run.Processors![0]);
                if (Find("noise", candidate, "max", repeat) is not { } record)
                {
                    await using Trial trial = await StartAsync(like, candidate, stop, recordAs: "noise");
                    await WarmUpAsync(trial, stop);
                    record = await MeasureAsync(trial, new Step("max", like.Run.Duration), repeat, 0, t => LoadAsync(Job(trial, like.Run.Duration), t), stop);
                    Save(record);
                }

                if (record.Invalid is null)
                {
                    rates[subject].Add(record.Metrics[Metric.Requests.Name]);
                }
            }
        }

        return rates.Values.Any(r => r.Count == 0)
            ? double.PositiveInfinity
            : Math.Abs(rates[SubjectNames.KestrelAgain].Average() / rates["kestrel"].Average() - 1);
    }

    /// <summary>Tests whether the load tool can send on time at the rates the full run needs.</summary>
    public async Task<RunRecord> MeasurePaceAsync(CancellationToken stop)
    {
        Scenario like = definition.Scenarios.Find(s => s.Name == Decision.MainScenario) ?? definition.Scenarios[0];
        Console.WriteLine("\npace: sending on time at 90% of Kestrel's maximum");
        double rate = 0.9 * folder.Records.Where(r => r.Invalid is null).Select(r => r.Metrics[Metric.Requests.Name]).DefaultIfEmpty(1000).Max();
        await using Trial trial = await StartAsync(like, new Candidate("kestrel", "bare", like.Run.Processors![0]), stop, recordAs: "pace");
        await WarmUpAsync(trial, stop);
        RunRecord record = await MeasureAsync(
            trial, new Step("rate90", like.Run.Duration), 1, rate, t => LoadAsync(Job(trial, like.Run.Duration) with { Rate = rate }, t), stop);
        Save(record);
        return record;
    }

    private IEnumerable<Candidate> Candidates(int processors) => definition.Subjects.SelectMany(s =>
        (s.Reference && s.Name == SubjectNames.Nginx ? ["reference"] : definition.Forms).Select(form => new Candidate(s.Name, form, processors)));

    private List<Candidate> Shuffled(List<Candidate> candidates, int index)
    {
        // The same order again when a run is resumed.
        Candidate[] order = [.. candidates];
        new Random(unchecked(folder.Info.Seed * 1000 + index)).Shuffle(order);
        return [.. order];
    }

    /// <summary>Keeps one subject's problem from ending the whole test.</summary>
    private async Task GuardedAsync(Scenario scenario, Candidate candidate, Func<Task> action, CancellationToken stop)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await action();
                return;
            }
            catch (SubjectUnavailableException e)
            {
                _leftOut.Add((scenario.Name, candidate));
                Note($"Left out: {candidate.Subject} ({candidate.Form}): {privacy.Clean(e.Message)}");
                return;
            }
            catch (Exception e) when (e is SubjectFailedException or IOException or SocketException or LoadToolException && !stop.IsCancellationRequested)
            {
                Console.WriteLine($"  {candidate}: {privacy.Clean(e.Message)}");
                if (attempt == Attempts)
                {
                    Note($"{scenario.Name}: {candidate}: {privacy.Clean(e.Message)}");
                    return;
                }
            }
        }
    }

    private void Note(string text)
    {
        if (!folder.Info.Notes.Contains(text))
        {
            Console.WriteLine($"  {text}");
            folder.SetInfo(folder.Info with { Notes = [.. folder.Info.Notes, text] });
        }
    }

    private async Task<double> FindMaximumAsync(Scenario scenario, Candidate candidate, CancellationToken stop)
    {
        if (Find(scenario.Name, candidate, "max", 0) is { Invalid: null } earlier)
        {
            return earlier.Metrics[Metric.Capacity.Name];
        }

        await using Trial trial = await StartAsync(scenario, candidate, stop);
        await WarmUpAsync(trial, stop);
        RunRecord record = await MeasureMaximumAsync(trial, 0, stop);
        Save(record);
        return record.Metrics.TryGetValue(Metric.Capacity.Name, out double capacity) && capacity > 0
            ? capacity
            : throw new SubjectFailedException($"no usable maximum: {record.Invalid ?? "no rate had a p99 under 10 ms"}");
    }

    private async Task RepeatAsync(Scenario scenario, Candidate candidate, int repeat, double own, double common, CancellationToken stop)
    {
        List<Step> steps = [.. Step.Of(scenario, repeat).Where(s => !IsDone(scenario.Name, candidate, s.Name, repeat))];
        if (steps.Count == 0)
        {
            return;
        }

        await using Trial trial = await StartAsync(scenario, candidate, stop);
        if (scenario.Background != BackgroundKind.Idle)
        {
            await WarmUpAsync(trial, stop);
        }

        foreach (Step step in steps)
        {
            await Task.Delay(Step.Pause, stop);
            for (int attempt = 1; attempt <= Attempts; attempt++)
            {
                RunRecord? record = await RunStepAsync(trial, step, repeat, own, common, stop);
                if (record is null)
                {
                    break;
                }

                Save(record);
                if (record.Invalid is null || record.LimitedByNetwork)
                {
                    break;
                }
            }
        }
    }

    /// <summary>Returns null when the step does not apply, such as a check without a second tool.</summary>
    private async Task<RunRecord?> RunStepAsync(Trial trial, Step step, int repeat, double own, double common, CancellationToken stop)
    {
        Scenario scenario = trial.Scenario;
        switch (scenario.Kind)
        {
            case ScenarioKind.Background:
                return await MeasureBackgroundAsync(trial, step, repeat, stop);
            case ScenarioKind.Overload:
                return await MeasureOverloadAsync(trial, step, repeat, own, stop);
            case ScenarioKind.Soak:
                byte[][] requests = [.. scenario.Requests.Select(r => r.ToBytes($"{trial.Server}", r.Method == "POST" ? scenario.BodyBytes : 0, scenario.Chunked))];
                var job = new RawJob(trial.Server, requests, scenario.Run.Connections, [new RawPhase(step.Length, scenario.TrafficRate)]) { EngineProcessors = trial.EngineProcessors };
                return await MeasureAsync(trial, step, repeat, scenario.TrafficRate, t => new RawClient(job).RunAsync(t), stop);
            case ScenarioKind.Pipeline:
                return await MeasureAsync(trial, step, repeat, 0, t => LoadAsync(Job(trial, step.Length), t), stop);
        }

        if (step.Percent == 0)
        {
            return !step.Check ? await MeasureMaximumAsync(trial, repeat, stop)
                : !tools.HasBombardier ? null
                : await MeasureAsync(trial, step, repeat, 0, t => MaximumTool(Job(trial, step.Length)) == LoadResult.Bombardier
                    ? RawAsync(Job(trial, step.Length), t) : tools.BombardierAsync(Job(trial, step.Length), t), stop);
        }

        double rate = (step.Common ? common : own) * step.Percent / 100;
        LoadJob work = Job(trial, step.Length) with { Rate = rate };
        if (!step.Check)
        {
            return await MeasureAsync(trial, step, repeat, rate, t => LoadAsync(work, t), stop);
        }

        return !tools.HasOha || work.Chunked ? null
            : await MeasureAsync(trial, step, repeat, rate, t => definition.LatencyTool == LoadResult.Raw ? tools.OhaAsync(work, t) : RawAsync(work, t), stop);
    }

    /// <summary>
    /// As fast as the answers come first. If that makes p99 too high, the highest rate that does not
    /// is searched for.
    /// </summary>
    private async Task<RunRecord> MeasureMaximumAsync(Trial trial, int repeat, CancellationToken stop)
    {
        TimeSpan duration = trial.Scenario.Run.Duration;
        LoadResult? open = null;
        RunRecord record = await MeasureAsync(
            trial, new Step("max", duration), repeat, 0, async t => open = await LoadAsync(Job(trial, duration), t), stop);
        if (open is null || open.Requests == 0)
        {
            return record;
        }

        double low = open.Rate;
        if (open.P99 > P99LimitMs || open.Errors > 0)
        {
            low = 0;
            double high = open.Rate;
            for (int i = 0; i < Step.SearchTries; i++)
            {
                double middle = (low + high) / 2;
                LoadResult result = await LoadAsync(Job(trial, Step.SearchLength(duration)) with { Rate = middle }, stop);
                bool good = result.P99 <= P99LimitMs && result.Errors == 0 && result.Rate >= 0.95 * middle;
                (low, high) = good ? (middle, high) : (low, middle);
            }
        }

        if (linkBits > 0)
        {
            long bytes = Math.Max(trial.Scenario.BodyBytes, trial.ResponseBytes) + 300;
            double cap = linkBits * TargetLinkShare / 8 / bytes;
            if (low > cap)
            {
                low = cap;
                record = record with { LimitedByNetwork = true, Invalid = record.Invalid ?? "limited by the network" };
            }
        }

        int processors = trial.Candidate.Processors > 0 ? trial.Candidate.Processors : trial.SubjectProcessors;
        record.Metrics[Metric.Capacity.Name] = low;
        if (processors > 0)
        {
            record.Metrics[Metric.CapacityPerCore.Name] = low / processors;
        }

        record.Metrics[Metric.Startup.Name] = trial.Started.StartupMs;
        record.Metrics[Metric.ProgramSize.Name] = trial.Started.ProgramBytes;
        record.Metrics[Metric.IdleProcess.Name] = trial.Idle.PrivateBytes;
        record.Metrics[Metric.ActiveConnection.Name] =
            Math.Max(0, record.Metrics.GetValueOrDefault(Metric.PeakPrivate.Name) - trial.Idle.PrivateBytes) / trial.Scenario.Run.Connections;
        await host.CollectAsync(stop);
        record.Metrics[Metric.LeftOver.Name] = (await host.CountersAsync(stop)).PrivateBytes;
        return record;
    }

    private async Task<RunRecord> MeasureBackgroundAsync(Trial trial, Step step, int repeat, CancellationToken stop)
    {
        Scenario s = trial.Scenario;
        LoadJob traffic = Job(trial, step.Length) with { Rate = s.TrafficRate };
        if (step.Name == "clean")
        {
            return await MeasureAsync(trial, step, repeat, s.TrafficRate, t => LoadAsync(traffic, t), stop);
        }

        bool idle = s.Background == BackgroundKind.Idle;
        await host.CollectAsync(stop);
        Counters before = await host.CountersAsync(stop);
        await using Background background = await Background.StartAsync(trial.Server, s.Background, s.BackgroundCount, stop);
        Counters with = before;
        if (idle)
        {
            await host.CollectAsync(stop);
            with = await host.CountersAsync(stop);
        }
        else
        {
            // Let the attack reach its full strength.
            await Task.Delay(TimeSpan.FromSeconds(2), stop);
        }

        long actions = background.Actions;
        long refused = background.Refused;
        RunRecord record = await MeasureAsync(trial, step, repeat, idle ? s.TrafficRate : 0, t => LoadAsync(traffic, t), stop);
        if (idle)
        {
            record.Metrics[Metric.IdleConnection.Name] = (double)(with.PrivateBytes - before.PrivateBytes) / s.BackgroundCount;
            if (with.ManagedHeapBytes > 0)
            {
                record.Metrics[Metric.IdleConnectionManaged.Name] = (double)(with.ManagedHeapBytes - before.ManagedHeapBytes) / s.BackgroundCount;
            }

            int open = background.CountOpen();
            record.Metrics["idle_connections_open"] = open;
            return open < 0.99 * s.BackgroundCount && record.Invalid is null
                ? record with { Invalid = $"only {open} of {s.BackgroundCount} idle connections stayed open" }
                : record;
        }

        record.Metrics["background_actions"] = background.Actions - actions;
        record.Metrics["background_refused"] = background.Refused - refused;
        double wanted = s.TrafficRate * step.Length.TotalSeconds;
        double answered = record.Metrics.GetValueOrDefault(Metric.Requests.Name) * step.Length.TotalSeconds;
        record.Metrics["failed_share"] = Math.Clamp(1 - answered / wanted, 0, 1);
        return record;
    }

    private async Task<RunRecord> MeasureOverloadAsync(Trial trial, Step step, int repeat, double maximum, CancellationToken stop)
    {
        Scenario s = trial.Scenario;
        var slot = TimeSpan.FromMilliseconds(100);
        TimeSpan before = s.Run.Duration / 3;
        double normal = maximum / 2;
        var client = new RawClient(new RawJob(
            trial.Server,
            [s.Requests[0].ToBytes($"{trial.Server}")],
            s.Run.Connections,
            [new(before, normal), new(s.OverloadTime, maximum * s.OverloadPercent / 100), new(s.Run.Duration - before, normal)])
        { SlotLength = slot, EngineProcessors = trial.EngineProcessors });
        RunRecord record = await MeasureAsync(trial, step, repeat, 0, client.RunAsync, stop);
        int start = (int)(before / slot);
        int end = (int)((before + s.OverloadTime) / slot);

        // The last slot is only partly filled.
        double[] slots = [.. client.Slots.SkipLast(1).Select(h => h.PercentileMs(99))];
        int? recovered = Analysis.FindRecovery(slots, start, end);
        record.Metrics[Metric.Recovery.Name] = (recovered ?? slots.Length - end) * slot.TotalMilliseconds;
        record.Metrics["recovered"] = recovered is null ? 0 : 1;
        folder.Write($"histograms/{record.Name}-over-time.csv",
            "seconds,latency_p99_ms\n" + string.Concat(slots.Select((v, i) => string.Create(CultureInfo.InvariantCulture, $"{i * slot.TotalSeconds:F1},{v:0.###}\n"))));
        return record;
    }

    /// <summary>Runs one load and turns it into a record: figures, counters, and whether the test rules were kept.</summary>
    private async Task<RunRecord> MeasureAsync(
        Trial trial, Step step, int repeat, double wantedRate, Func<CancellationToken, Task<LoadResult>> load, CancellationToken stop)
    {
        DateTime started = DateTime.UtcNow;
        Counters before = await host.CountersAsync(stop);
        var sampler = new CounterSampler(host, step.Length < TimeSpan.FromSeconds(20) ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(1));
        var machine = new MachineLoad(trial.LocalAddress, linkBits);
        LoadResult? result = null;
        string? invalid = null;
        try
        {
            result = await load(stop);
        }
        catch (Exception e) when (e is LoadToolException or SocketException or IOException)
        {
            invalid = $"load tool: {privacy.Clean(e.Message)}";
        }
        finally
        {
            await sampler.StopAsync();
        }

        MachineUse use = machine.Stop();
        if (sampler.Failure is { } failure)
        {
            // Without counters there is nothing to compare, and the subject may be gone.
            Save(Record("the engine or the connection to it failed: " + privacy.Clean(failure.Message)));
            throw failure;
        }

        Counters after = await host.CountersAsync(stop);

        // The built-in client keeps processors busy by design and reports its real work itself.
        double loadShare = result is not null && result.Metrics.TryGetValue(RawClient.WorkShare, out double work) ? work : use.Cpu;
        bool network = use.Link > MachineLoad.Limit;
        invalid ??= result!.Requests == 0 ? $"no request succeeded: {privacy.Clean(result.ErrorText)}"
            : network ? string.Create(CultureInfo.InvariantCulture, $"limited by the network: {use.Link:P0} of the link was used")
            : !host.IsLocal && loadShare > MachineLoad.Limit ? string.Create(CultureInfo.InvariantCulture, $"the load tool used {loadShare:P0} of its processor time")
            : result.Metrics.GetValueOrDefault(RawClient.LateStart) > RawClient.LateStartLimitMs
                ? string.Create(CultureInfo.InvariantCulture, $"the load tool itself was late: {result.Metrics[RawClient.LateStart]:F1} ms at p99")
            : wantedRate > 0 && result.Rate < 0.95 * wantedRate ? string.Create(CultureInfo.InvariantCulture, $"only {result.Rate:F0} of {wantedRate:F0} requests per second were reached")
            : null;

        RunRecord record = Record(invalid) with { LimitedByNetwork = network };
        record.Metrics["load_cpu_share"] = loadShare;
        if (use.Link is { } link)
        {
            record.Metrics["link_share"] = link;
        }

        if (result is not null)
        {
            AddFigures(record.Metrics, trial, result, before, after, sampler);
            folder.Write($"histograms/{record.Name}.csv", result.HistogramCsv);
        }

        folder.Write($"counters/{record.Name}.csv", sampler.ToCsv());
        return record;

        RunRecord Record(string? reason) => new()
        {
            Scenario = trial.RecordAs,
            Subject = trial.Candidate.Subject,
            Form = trial.Candidate.Form,
            Processors = trial.Candidate.Processors,
            Step = step.Name,
            Repeat = repeat,
            Tool = result?.Tool ?? "none",
            StartedUtc = started,
            Invalid = reason,
        };
    }

    private static void AddFigures(
        SortedDictionary<string, double> metrics, Trial trial, LoadResult result, Counters before, Counters after, CounterSampler sampler)
    {
        foreach ((string name, double value) in result.Metrics)
        {
            metrics[name] = value;
        }

        double requests = Math.Max(1, result.Requests);
        double seconds = (after.UptimeMs - before.UptimeMs) / 1000.0;
        double user = after.UserMs - before.UserMs;
        double kernel = after.KernelMs - before.KernelMs;
        metrics[Metric.Requests.Name] = result.Rate;
        metrics[Metric.Errors.Name] = result.Errors;
        if (trial.Scenario.Requests.Count == 1)
        {
            metrics[Metric.Bandwidth.Name] = result.Rate * Math.Max(trial.Scenario.BodyBytes, trial.ResponseBytes);
        }

        metrics[Metric.Cpu.Name] = (user + kernel) * 1000 / requests;
        metrics[Metric.CpuUser.Name] = user * 1000 / requests;
        metrics[Metric.CpuKernel.Name] = kernel * 1000 / requests;
        metrics[Metric.CpuShare.Name] = (user + kernel) / 1000 / seconds;

        Counters[] all = [before, .. sampler.Samples.Select(s => s.Counters), after];
        metrics[Metric.PeakPrivate.Name] = all.Max(c => c.PrivateBytes);
        metrics[Metric.PeakWorkingSet.Name] = all.Max(c => c.WorkingSetBytes);
        metrics[Metric.Threads.Name] = all.Max(c => c.Threads);
        metrics[Metric.Handles.Name] = all.Max(c => c.Handles);

        // nginx has no garbage collector, and zeros would look like a measurement.
        if (after.ManagedHeapBytes > 0)
        {
            metrics[Metric.Allocated.Name] = (after.AllocatedBytes - before.AllocatedBytes) / requests;
            metrics[Metric.GcCount.Name] = after.Gen0 - before.Gen0;
            metrics[Metric.GcPause.Name] = (after.GcPauseMs - before.GcPauseMs) / seconds;
        }

        if (trial.Scenario.Kind == ScenarioKind.Soak)
        {
            // The first tenth is still warming up.
            List<(double, double)> later = [.. sampler.Samples.Skip(sampler.Samples.Count / 10).Select(s => (s.Seconds / 3600, (double)s.Counters.PrivateBytes))];
            metrics[Metric.Growth.Name] = Analysis.Slope(later);
        }
    }

    private async Task<Trial> StartAsync(Scenario scenario, Candidate candidate, CancellationToken stop, string? recordAs = null)
    {
        StartedSubject started = await host.StartAsync(candidate, scenario.Name, stop);
        try
        {
            folder.Write($"config/{scenario.Name}-{candidate.Subject}-{candidate.Form}-p{candidate.Processors}.conf", privacy.Clean(started.Config));

            // One request first, so that code that runs only once is not counted as memory per connection.
            using var first = new RawConnection(started.Server);
            await first.ConnectAsync(stop: stop);
            await first.SendAsync(new RequestFile("GET", "/", []).ToBytes($"{started.Server}"), stop);
            await first.ReadResponseAsync(stop);
            await host.CollectAsync(stop);
            Counters idle = await host.CountersAsync(stop);
            return new Trial(host, scenario, recordAs ?? scenario.Name, candidate, started, idle);
        }
        catch
        {
            await host.StopAsync();
            throw;
        }
    }

    private async Task WarmUpAsync(Trial trial, CancellationToken stop)
    {
        Console.WriteLine($"  {trial.Candidate}: warming up");
        LoadJob job = Job(trial, trial.Scenario.Run.Warmup);
        await LoadAsync(trial.Scenario.TrafficRate > 0 ? job with { Rate = trial.Scenario.TrafficRate } : job, stop);
    }

    /// <summary>Uses an external tool where one can do the work, and the built-in client elsewhere.</summary>
    private Task<LoadResult> LoadAsync(LoadJob job, CancellationToken stop) =>
        (job.Rate > 0 ? RateTool(job) : MaximumTool(job)) switch
        {
            LoadResult.Oha => tools.OhaAsync(job, stop),
            LoadResult.Bombardier => tools.BombardierAsync(job, stop),
            _ => RawAsync(job, stop),
        };

    private string RateTool(LoadJob job) => tools.HasOha && !job.Chunked && definition.LatencyTool == LoadResult.Oha ? LoadResult.Oha : LoadResult.Raw;

    private string MaximumTool(LoadJob job) => job.Pipeline > 1 || job.Chunked ? LoadResult.Raw
        : tools.HasOha ? LoadResult.Oha
        : tools.HasBombardier ? LoadResult.Bombardier : LoadResult.Raw;

    private static Task<LoadResult> RawAsync(LoadJob job, CancellationToken stop) =>
        new RawClient(RawJob.From(job, IPEndPoint.Parse(job.Target.Authority))).RunAsync(stop);

    private static LoadJob Job(Trial trial, TimeSpan duration)
    {
        Scenario s = trial.Scenario;
        return new LoadJob(new Uri($"http://{trial.Server}"), s.Requests[0], s.Run.Connections, duration)
        {
            EngineProcessors = trial.EngineProcessors,
            NewConnections = s.NewConnections, BodyBytes = s.BodyBytes, Chunked = s.Chunked, Pipeline = s.Pipeline,
        };
    }

    private void Save(RunRecord record)
    {
        folder.Add(record);
        string figures = string.Join(", ", new[] { Metric.Requests, Metric.P50, Metric.P99, Metric.Cpu }
            .Where(m => record.Metrics.ContainsKey(m.Name))
            .Select(m => string.Create(CultureInfo.InvariantCulture, $"{m.Title.ToLowerInvariant()} {record.Metrics[m.Name]:#,0.###}")));
        Console.WriteLine($"  {record.Name} [{record.Tool}]: {(record.Invalid is null ? figures : "THROWN OUT: " + record.Invalid)}");
    }

    private RunRecord? Find(string scenario, Candidate c, string step, int repeat) => folder.Records.LastOrDefault(r =>
        r.Scenario == scenario && r.Subject == c.Subject && r.Form == c.Form && r.Processors == c.Processors && r.Step == step && r.Repeat == repeat);

    /// <summary>Done means a good result, or as many bad ones as are allowed.</summary>
    private bool IsDone(string scenario, Candidate c, string step, int repeat) => Find(scenario, c, step, repeat) is { } last
        && (last.Invalid is null || last.LimitedByNetwork || folder.Records.Count(r => r.Name == last.Name) >= Attempts);

    /// <summary>A started subject. Disposing it stops the subject.</summary>
    private sealed class Trial(ISubjectHost host, Scenario scenario, string recordAs, Candidate candidate, StartedSubject started, Counters idle) : IAsyncDisposable
    {
        public Scenario Scenario => scenario;

        /// <summary>The scenario name in the results.</summary>
        public string RecordAs => recordAs;

        public Candidate Candidate => candidate;

        public StartedSubject Started => started;

        public IPEndPoint Server => started.Server;

        /// <summary>Counters before any load.</summary>
        public Counters Idle => idle;

        public int SubjectProcessors => idle.Processors;

        public long ResponseBytes { get; } = Endpoints.Find(scenario.Requests[0].Path)?.Length ?? 0;

        /// <summary>This machine's address on the way to the server, or null on one machine.</summary>
        /// <summary>Processors the load client must leave alone, because the engine runs on this machine.</summary>
        public int EngineProcessors => LocalAddress is null ? Candidate.Processors : 0;

        public IPAddress? LocalAddress { get; } = host.IsLocal ? null : RouteTo(started.Server);

        public async ValueTask DisposeAsync() => await host.StopAsync();

        private static IPAddress RouteTo(IPEndPoint server)
        {
            using var probe = new Socket(server.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(server);
            return ((IPEndPoint)probe.LocalEndPoint!).Address;
        }
    }
}
