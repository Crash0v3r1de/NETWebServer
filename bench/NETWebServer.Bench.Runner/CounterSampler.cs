using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using NETWebServer.Bench.Common;
using NETWebServer.Bench.Runner.Subjects;

namespace NETWebServer.Bench.Runner;

/// <summary>Reads a subject's counters at a steady pace while load runs.</summary>
internal sealed class CounterSampler
{
    private readonly ISubjectHost _host;
    private readonly TimeSpan _interval;
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly CancellationTokenSource _stop = new();
    private readonly List<(double Seconds, Counters Counters)> _samples = [];
    private readonly Task _task;

    public CounterSampler(ISubjectHost host, TimeSpan interval)
    {
        _host = host;
        _interval = interval;
        _task = SampleAsync();
    }

    /// <summary>Why reading stopped early, or null.</summary>
    public Exception? Failure { get; private set; }

    public IReadOnlyList<(double Seconds, Counters Counters)> Samples => _samples;

    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        await _task;
        _stop.Dispose();
    }

    public string ToCsv()
    {
        var csv = new StringBuilder("seconds,private_bytes,working_set_bytes,managed_heap_bytes,allocated_bytes,gen0,gen1,gen2,gc_pause_ms,user_ms,kernel_ms,threads,handles,connections\n");
        foreach ((double seconds, Counters c) in _samples)
        {
            csv.Append(CultureInfo.InvariantCulture, $"{seconds:F2},{c.PrivateBytes},{c.WorkingSetBytes},{c.ManagedHeapBytes},{c.AllocatedBytes},{c.Gen0},{c.Gen1},{c.Gen2},{c.GcPauseMs},{c.UserMs},{c.KernelMs},{c.Threads},{c.Handles},{c.Connections}\n");
        }

        return csv.ToString();
    }

    private async Task SampleAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                // Not cancelled while waiting for an answer: that would break the conversation.
                Counters counters = await _host.CountersAsync(CancellationToken.None);
                _samples.Add((Stopwatch.GetElapsedTime(_started).TotalSeconds, counters));
                await Task.Delay(_interval, _stop.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped as planned.
        }
        catch (Exception e) when (e is SubjectFailedException or IOException or SocketException)
        {
            Failure = e;
        }
    }
}
