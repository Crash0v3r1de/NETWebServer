using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using NETWebServer.Bench.Common;
using NETWebServer.Bench.Runner.Remote;
using NETWebServer.Configuration;

namespace NETWebServer.Bench.Runner.Subjects;

/// <summary>Runs subjects as child programs of this one.</summary>
internal sealed class LocalSubjectHost(Layout layout, BenchDefinition definition, IPEndPoint listen, string? nginxProgram) : ISubjectHost
{
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(30);

    private const string SocketThreads = "DOTNET_SYSTEM_NET_SOCKETS_THREAD_COUNT";
    private const string SocketInline = "DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS";

    private readonly SemaphoreSlim _turn = new(1, 1);
    private Process? _process;
    private Task<string> _error = Task.FromResult("");
    private bool _isNginx;

    /// <summary>
    /// On Linux .NET handles all sockets on one thread per 30 processors. That is too few for the
    /// built-in load client, which then becomes the limit of the test. .NET reads these settings
    /// when the first socket is made. They are for this program only: subjects run with the defaults.
    /// </summary>
    public static void PrepareRunner()
    {
        System.Environment.SetEnvironmentVariable(SocketThreads, Math.Max(1, System.Environment.ProcessorCount / 2).ToString(CultureInfo.InvariantCulture));
        System.Environment.SetEnvironmentVariable(SocketInline, "1");
    }

    public bool IsLocal => true;

    public string Os => OperatingSystem.IsWindows() ? "windows" : "linux";

    public string Environment => MachineInfo.Describe();

    public IReadOnlyList<string> Available { get; } =
    [
        .. new[] { "own", "kestrel", "hybrid" }.Where(name => File.Exists(layout.Subject(name))),
        .. File.Exists(layout.Subject("kestrel")) ? [SubjectNames.KestrelAgain] : Array.Empty<string>(),
        .. nginxProgram is not null ? [SubjectNames.Nginx] : Array.Empty<string>(),
    ];

    public Task<bool> IsHttpFilteredAsync(CancellationToken stop) => FilterProbe.IsFilteredHereAsync(stop);

    public async Task<StartedSubject> StartAsync(Candidate candidate, string scenario, CancellationToken stop)
    {
        await StopAsync();
        if (!Available.Contains(candidate.Subject))
        {
            throw new SubjectUnavailableException($"{candidate.Subject} is not in this package");
        }

        Scenario settings = definition.Scenarios.Find(s => s.Name == scenario) ?? throw new SubjectUnavailableException($"unknown scenario \"{scenario}\"");
        _isNginx = candidate.Subject == SubjectNames.Nginx;
        if (_isNginx && settings.IsUpload)
        {
            throw new SubjectUnavailableException("nginx cannot count upload bytes without extra modules, so it is left out of uploads");
        }

        string program = _isNginx ? nginxProgram! : layout.Subject(SubjectNames.Engine(candidate.Subject));
        SubjectSettings subject = Settings(candidate, settings);
        string config = _isNginx ? NginxConfig.Write(layout.Work, subject) : subject.ToConfig();
        string configPath = Path.Combine(layout.Work, "subject.conf");
        await File.WriteAllTextAsync(configPath, config, stop);

        long started = Stopwatch.GetTimestamp();
        _process = Process.Start(StartInfo(program, configPath, candidate.Processors))!;
        _error = _process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(StartLimit);
        try
        {
            string? line = _isNginx ? await WaitForNginxAsync(limit.Token) : await _process.StandardOutput.ReadLineAsync(limit.Token);
            if (line is null || !line.StartsWith("READY ", StringComparison.Ordinal))
            {
                await _process.WaitForExitAsync(limit.Token);
                string text = Tail(await _error);
                throw _process.ExitCode == SubjectProgram.FormNotSupported
                    ? new SubjectUnavailableException(text)
                    : new SubjectFailedException($"{candidate.Subject} did not start: {text}");
            }
        }
        catch (Exception e) when (e is not SubjectUnavailableException)
        {
            await StopAsync();
            throw e is OperationCanceledException && !stop.IsCancellationRequested
                ? new SubjectFailedException($"{candidate.Subject} was not ready after {StartLimit.TotalSeconds} s")
                : e;
        }

        return new StartedSubject(listen, Stopwatch.GetElapsedTime(started).TotalMilliseconds, new FileInfo(program).Length, config);
    }

    public async Task<Counters> CountersAsync(CancellationToken stop)
    {
        if (_isNginx)
        {
            return ProcessTree.Read(_process ?? throw NotRunning());
        }

        string answer = await AskAsync("counters", stop);
        try
        {
            return Counters.Parse(answer);
        }
        catch (JsonException)
        {
            throw new SubjectFailedException("the subject gave counters that cannot be read");
        }
    }

    public Task CollectAsync(CancellationToken stop) => _isNginx ? Task.CompletedTask : AskAsync("gc", stop);

    public async Task StopAsync()
    {
        if (_process is not { } process)
        {
            return;
        }

        _process = null;
        try
        {
            if (!process.HasExited && !_isNginx)
            {
                // The subject also stops when its input ends, for example if this program is killed.
                process.StandardInput.Close();
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await process.WaitForExitAsync(limit.Token);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException)
        {
            // It is stopped the hard way below.
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }

            process.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _turn.Dispose();
    }

    private async Task<string> AskAsync(string command, CancellationToken stop)
    {
        await _turn.WaitAsync(stop);
        try
        {
            Process process = _process ?? throw NotRunning();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            limit.CancelAfter(AnswerLimit);
            await process.StandardInput.WriteLineAsync(command.AsMemory(), limit.Token);
            await process.StandardInput.FlushAsync(limit.Token);
            return await process.StandardOutput.ReadLineAsync(limit.Token)
                ?? throw new SubjectFailedException($"the subject stopped by itself: {Tail(await _error)}");
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            throw new SubjectFailedException($"the subject did not answer \"{command}\" within {AnswerLimit.TotalSeconds} s");
        }
        catch (IOException)
        {
            throw new SubjectFailedException($"the subject stopped by itself: {Tail(await _error)}");
        }
        finally
        {
            _turn.Release();
        }
    }

    private SubjectSettings Settings(Candidate candidate, Scenario scenario)
    {
        // Written and read back through the real parser, so that a wrong limit is reported with its name.
        string text = string.Concat(scenario.Run.Limits.Select(l => $"{l.Key} {ConfigValue.Quote(l.Value)};\n"));
        string path = Path.Combine(layout.Work, "limits.conf");
        File.WriteAllText(path, text);
        SubjectSettings settings = SubjectSettings.Load(path);
        settings.Listen = listen;
        settings.Form = candidate.Form == "integrated" ? SubjectForm.Integrated : SubjectForm.Bare;
        settings.Processors = candidate.Processors;
        return settings;
    }

    private ProcessStartInfo StartInfo(string program, string configPath, int processors)
    {
        var info = new ProcessStartInfo(program)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = layout.Work,
        };
        info.Environment.Remove(SocketThreads);
        info.Environment.Remove(SocketInline);
        if (processors > 0 && processors < System.Environment.ProcessorCount)
        {
            if (OperatingSystem.IsLinux())
            {
                info.FileName = "taskset";
                info.ArgumentList.Add("--cpu-list");
                info.ArgumentList.Add(string.Create(CultureInfo.InvariantCulture, $"0-{processors - 1}"));
                info.ArgumentList.Add(program);
            }
            else
            {
                // The subject sets its own affinity, but .NET sizes its thread pool before that.
                info.Environment["DOTNET_PROCESSOR_COUNT"] = processors.ToString(CultureInfo.InvariantCulture);
            }
        }

        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(configPath);
        if (_isNginx)
        {
            info.ArgumentList.Add("-p");
            info.ArgumentList.Add(layout.Work);
        }

        return info;
    }

    private async Task<string?> WaitForNginxAsync(CancellationToken stop)
    {
        while (!_process!.HasExited)
        {
            try
            {
                using var probe = new Load.RawConnection(listen);
                await probe.ConnectAsync(stop: stop);
                return $"READY {listen}";
            }
            catch (System.Net.Sockets.SocketException)
            {
                await Task.Delay(20, stop);
            }
        }

        return null;
    }

    private static SubjectFailedException NotRunning() => new("no subject is running");

    private static string Tail(string text) => text.Trim() is { Length: > 1000 } full ? full[^1000..] : text.Trim();
}
