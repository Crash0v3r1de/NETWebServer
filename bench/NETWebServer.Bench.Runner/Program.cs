using System.Net;
using System.Net.Sockets;
using NETWebServer.Bench.Report;
using NETWebServer.Bench.Runner.Load;
using NETWebServer.Bench.Runner.Remote;
using NETWebServer.Bench.Runner.Subjects;
using NETWebServer.Configuration;

namespace NETWebServer.Bench.Runner;

internal static class Program
{
    private const int UsageError = 2;

    private static async Task<int> Main(string[] args)
    {
        LocalSubjectHost.PrepareRunner();
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            // Subjects are stopped first. A second Ctrl+C ends the program at once.
            e.Cancel = !stop.IsCancellationRequested;
            stop.Cancel();
        };
        Options options;
        try
        {
            options = Options.Parse(args);
        }
        catch (ArgumentException e)
        {
            Console.Error.WriteLine($"nws-bench: {e.Message}\n{Options.Usage}");
            return UsageError;
        }

        Layout? layout = null;
        try
        {
            if (options.Command == RunnerCommand.Report)
            {
                return WriteReport(options);
            }

            layout = new Layout(options.Root, options.Results);
            return options.Command switch
            {
                RunnerCommand.Server => await ServeAsync(options, layout, stop.Token),
                RunnerCommand.Load => await LoadAsync(options, layout, stop.Token),
                _ => await LocalAsync(options, layout, stop.Token),
            };
        }
        catch (ArgumentException e)
        {
            Console.Error.WriteLine($"nws-bench: {e.Message}");
            return UsageError;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            Console.Error.WriteLine("Stopped. The same command continues a full run.");
            return 1;
        }
        catch (Exception e) when (e is ConfigException or IOException or SocketException or UnauthorizedAccessException or InvalidDataException
            or ControlException or SubjectFailedException or SubjectUnavailableException or LoadToolException)
        {
            Console.Error.WriteLine($"nws-bench: {e.Message}");
            return 1;
        }
        finally
        {
            if (layout is not null)
            {
                Directory.Delete(layout.Work, recursive: true);
            }
        }
    }

    private static async Task<int> LocalAsync(Options options, Layout layout, CancellationToken stop)
    {
        BenchDefinition definition = LoadDefinition(options, layout, options.Quick);
        await using var host = new LocalSubjectHost(layout, definition, new IPEndPoint(IPAddress.Loopback, SpeedTest.Port), options.Nginx);
        return await new Session(options, layout, definition, host, new Privacy(layout), null).RunAsync(stop);
    }

    private static async Task<int> LoadAsync(Options options, Layout layout, CancellationToken stop)
    {
        IPAddress server = options.Server ?? throw new ArgumentException("--server is needed: the address machine A shows");
        if (!TargetGuard.IsAllowed(server))
        {
            throw new ArgumentException("the server must be on this machine or a private network; load and attacks are never sent to a public address");
        }

        byte[] code = OneTimeCode.ToKey(options.Code) ?? throw new ArgumentException("--code is needed: the 20 characters machine A shows");
        BenchDefinition definition = LoadDefinition(options, layout, options.Quick);
        await using var host = new RemoteSubjectHost(new IPEndPoint(server, options.Port), code, definition.Hash, options.Quick);
        await host.ConnectAsync(stop);
        LinkSpeed? speed = null;
        if (!options.Estimate)
        {
            Console.WriteLine("Measuring the network...");
            speed = await host.MeasureSpeedAsync(stop);
        }

        return await new Session(options, layout, definition, host, new Privacy(layout, server.ToString()), speed).RunAsync(stop);
    }

    private static async Task<int> ServeAsync(Options options, Layout layout, CancellationToken stop)
    {
        if (options.Listen is not { } address || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
        {
            string choices = string.Join("\n  ", Dns.GetHostAddresses("").Where(a => TargetGuard.IsAllowed(a) && !a.IsIPv6LinkLocal));
            throw new ArgumentException($"--listen is needed: the one address of this machine to use, on the test network. This machine has:\n  {choices}\n");
        }

        if (!TargetGuard.IsAllowed(address))
        {
            throw new ArgumentException("--listen must be an address on a private network");
        }

        var listen = new IPEndPoint(address, options.Port);
        var subjects = new IPEndPoint(address, SpeedTest.Port);
        (BenchDefinition, ISubjectHost)[] choicesByQuick = [.. new[] { false, true }.Select(quick =>
        {
            BenchDefinition definition = LoadDefinition(options, layout, quick);
            return (definition, (ISubjectHost)new LocalSubjectHost(layout, definition, subjects, options.Nginx));
        })];
        string code = OneTimeCode.Create();
        var privacy = new Privacy(layout, [address.ToString(), .. options.Client is { } c ? [c.ToString()] : Array.Empty<string>()]);
        var role = new ServerRole(quick => choicesByQuick[quick ? 1 : 0], listen, options.Client, OneTimeCode.ToKey(code)!, privacy.Clean);

        Console.WriteLine($"NETWebServer benchmark, server role, {MachineInfo.Version}");
        Console.WriteLine($"Address: {address}   control port {options.Port}, test port {SpeedTest.Port}");
        Console.WriteLine($"One-time code: {code}");
        Console.WriteLine($"\n{FirewallAdvice.Text(address, options.Client, options.Port)}\n");
        Console.WriteLine("Waiting for the load machine. Press Ctrl+C to end; the code then stops working.");
        return await role.RunAsync(stop) ? 0 : 1;
    }

    private static int WriteReport(Options options)
    {
        if (options.Folders.Length == 0)
        {
            throw new ArgumentException("name at least one result folder");
        }

        RunFolder[] runs = [.. options.Folders.Select(RunFolder.Open)];
        foreach (RunFolder run in runs)
        {
            ReportWriter.Write(run, options.Round);
            Console.WriteLine($"Written: {Path.Combine(run.Path, "report.html")}");
        }

        if (options.Output is { } output)
        {
            ReportWriter.WriteCombined(runs, output, options.Round);
            Console.WriteLine($"Written: {Path.Combine(output, "report.html")}");
        }

        return 0;
    }

    private static BenchDefinition LoadDefinition(Options options, Layout layout, bool quick)
    {
        BenchDefinition definition = BenchDefinition.Load(options.Definition ?? layout.Definition(quick));
        if (options.Subjects.Length > 0)
        {
            definition.UseOnly(options.Subjects);
        }

        return definition;
    }
}
