using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime;
using NETWebServer.Configuration;

namespace NETWebServer.Bench.Common;

/// <summary>One engine under test.</summary>
public interface ISubject
{
    /// <summary>Connections open now.</summary>
    long Connections { get; }

    /// <summary>Returns once connections are accepted.</summary>
    Task StartAsync();

    Task StopAsync();
}

/// <summary>Thrown by a subject that does not have the requested form.</summary>
public sealed class FormNotSupportedException(string message) : Exception(message);

/// <summary>
/// The part every subject shares: command line, configuration, and the conversation with the runner
/// over standard input and output. The contract is in <c>bench/README.md</c>.
/// </summary>
public static class SubjectProgram
{
    public const int Failed = 1;
    public const int UsageError = 2;
    public const int FormNotSupported = 3;

    public static async Task<int> RunAsync(string[] args, Func<SubjectSettings, ISubject> create)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(create);
        if (args is not ["-c", string path])
        {
            await Console.Error.WriteLineAsync("usage: -c subject.conf");
            return UsageError;
        }

        try
        {
            SubjectSettings settings = SubjectSettings.Load(path);
            LimitProcessors(settings.Processors);
            ISubject subject = create(settings);
            await subject.StartAsync();
            Console.WriteLine($"READY {settings.Listen}");
            await AnswerAsync(subject);
            await subject.StopAsync();
            return 0;
        }
        catch (FormNotSupportedException e)
        {
            await Console.Error.WriteLineAsync(e.Message);
            return FormNotSupported;
        }
        catch (Exception e) when (e is ConfigException or IOException or UnauthorizedAccessException or SocketException)
        {
            await Console.Error.WriteLineAsync(e.Message);
            return Failed;
        }
    }

    private static async Task AnswerAsync(ISubject subject)
    {
        while (await Console.In.ReadLineAsync() is { } command)
        {
            switch (command)
            {
                case "counters":
                    Console.WriteLine(Counters.Read(subject.Connections).ToJson());
                    break;
                case "gc":
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    Console.WriteLine("OK");
                    break;
                case "quit":
                    return;
                default:
                    Console.WriteLine("ERROR unknown command");
                    break;
            }
        }
    }

    /// <summary>
    /// Windows applies this to every thread at once. On Linux it would reach only one thread, so the
    /// runner starts the subject through <c>taskset</c> there.
    /// </summary>
    private static void LimitProcessors(int count)
    {
        if (OperatingSystem.IsWindows() && count > 0 && count < Environment.ProcessorCount)
        {
            using Process self = Process.GetCurrentProcess();
            self.ProcessorAffinity = (nint)((1L << count) - 1);
        }
    }
}
