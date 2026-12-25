using System.ComponentModel;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using NETWebServer.Logging;
using NETWebServer.Php.Contracts;
using NETWebServer.Platform;
using NETWebServer.Platform.Process;

namespace NETWebServer.PhpHost;

/// <summary>Keeps the workers of one pool running.</summary>
internal sealed class Supervisor : IDisposable
{
    /// <summary>A worker that lives this long has started properly.</summary>
    private static readonly TimeSpan StartTime = TimeSpan.FromMilliseconds(500);

    /// <summary>A crash after this time is not counted together with earlier ones.</summary>
    private static readonly TimeSpan GoodTime = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan FirstDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan LongestDelay = TimeSpan.FromSeconds(30);

    /// <summary>How long a request in progress may take while its worker is being replaced.</summary>
    private static readonly TimeSpan DrainTime = TimeSpan.FromMinutes(2);

    /// <summary>How long a new worker needs at most to take up a client that is waiting already.</summary>
    private static readonly TimeSpan ServeTime = TimeSpan.FromSeconds(2);

    private readonly ErrorLog _log;
    private readonly Lock _lock = new();
    private readonly List<Worker> _workers = [];
    private readonly SemaphoreSlim _changing = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly AnonymousPipeServerStream _output = new(PipeDirection.In, HandleInheritability.None);
    private readonly Thread _reader;
    private Socket? _listener;
    private volatile WorkerPlan _plan;
    private long _started;
    private long _crashes;

    public Supervisor(WorkerPlan plan, ErrorLog log)
    {
        _plan = plan;
        _log = log;
        _reader = new Thread(ReadOutput, 128 * 1024) { IsBackground = true, Name = "nws-php-output" };
        _reader.Start();
    }

    public PoolStatus Status
    {
        get
        {
            WorkerPlan plan = _plan;
            lock (_lock)
            {
                ChildProcess[] children = [.. _workers.Select(w => w.Child).OfType<ChildProcess>()];
                int running = plan.Php.IsManager ? (children.Length > 0 ? plan.Pool.Workers : 0) : children.Length;
                return new PoolStatus(plan.Pool.Workers, running, Interlocked.Read(ref _started), Interlocked.Read(ref _crashes), children.Sum(c => c.Memory));
            }
        }
    }

    /// <summary>Opens the pipe or socket and starts the workers.</summary>
    /// <exception cref="Win32Exception">The pipe cannot be created.</exception>
    /// <exception cref="IOException">The socket cannot be created.</exception>
    public void Start()
    {
        PhpPool pool = _plan.Pool;
        if (!OperatingSystem.IsWindows() && !_plan.Php.IsManager)
        {
            _listener = LocalSocket.Listen(pool.Socket, forGroup: true, backlog: 511);
        }

        Resize(_plan);
    }

    /// <summary>
    /// PHP-FPM opens the socket itself, some time after it was started. Waits for that, because the
    /// web server would get errors until then. Returns false if PHP-FPM does not run.
    /// </summary>
    public async Task<bool> WaitForSocketAsync(TimeSpan patience)
    {
        long end = Environment.TickCount64 + (long)patience.TotalMilliseconds;
        while (_plan.Php.IsManager)
        {
            using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await probe.ConnectAsync(new UnixDomainSocketEndPoint(_plan.Pool.Socket)).ConfigureAwait(false);
                return true;
            }
            catch (SocketException)
            {
                lock (_lock)
                {
                    if (_workers.Exists(w => w.Failures > 0) || Environment.TickCount64 > end)
                    {
                        return false;
                    }
                }
            }

            await Task.Delay(20).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Replaces the workers with those of a new plan, half of them at a time, so that requests are
    /// served all the time. If the first ones fail, the old plan is used again.
    /// </summary>
    /// <returns>Whether the new plan is in use.</returns>
    public async Task<bool> ReloadAsync(WorkerPlan plan)
    {
        await _changing.WaitAsync().ConfigureAwait(false);
        try
        {
            WorkerPlan old = _plan;
            if (plan.Php.IsManager != old.Php.IsManager)
            {
                _log.Write(LogLevel.Error, LogEvent.PoolFailed, "changing between php-fpm and php-cgi needs a restart of the pool");
                return false;
            }

            _plan = plan;
            Worker[] workers;
            lock (_lock)
            {
                workers = [.. _workers.Take(plan.Php.IsManager ? 1 : plan.Pool.Workers)];
            }

            foreach (Worker[] some in workers.Chunk(Math.Max(1, workers.Length / 2)))
            {
                bool[] good = await Task.WhenAll(some.Select(w => ReplaceAsync(w, plan))).ConfigureAwait(false);
                if (Array.Exists(good, g => !g))
                {
                    // Workers that already have the new plan get the old one when they are replaced the next time.
                    _plan = old;
                    return false;
                }
            }

            Resize(plan);
            return true;
        }
        finally
        {
            _changing.Release();
        }
    }

    /// <summary>Lets requests in progress finish, and then ends everything.</summary>
    public async Task StopAsync(TimeSpan patience)
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        Worker[] workers;
        lock (_lock)
        {
            workers = [.. _workers];
        }

        var all = Task.WhenAll(workers.Select(w => w.Done));
        long end = Environment.TickCount64 + (long)patience.TotalMilliseconds;
        while (!all.IsCompleted && Environment.TickCount64 < end)
        {
            Array.ForEach(workers, AskToEnd);
            await Task.WhenAny(all, Task.Delay(500)).ConfigureAwait(false);
        }

        foreach (Worker worker in workers)
        {
            Kill(worker);
        }

        await all.ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (Worker worker in _workers)
            {
                worker.Child?.Dispose();
                worker.Slot.Dispose();
            }

            _workers.Clear();
        }

        if (_listener is not null)
        {
            _listener.Dispose();
            File.Delete(_plan.Pool.Socket);
        }

        // Reading ends when nobody holds the other end any more. Closing the pipe under a thread
        // that reads it would block on Linux.
        _output.DisposeLocalCopyOfClientHandle();
        if (_reader.Join(TimeSpan.FromSeconds(1)))
        {
            _output.Dispose();
        }

        _stop.Dispose();
    }

    /// <summary>Adds workers that are missing and retires those that are too many.</summary>
    private void Resize(WorkerPlan plan)
    {
        int count = plan.Php.IsManager ? 1 : plan.Pool.Workers;
        lock (_lock)
        {
            while (_workers.Count < count)
            {
                var worker = new Worker(CreateSlot(plan, _workers.Count, _workers.Count == 0));
                _workers.Add(worker);
                worker.Done = Task.Run(() => RunAsync(worker));
            }

            foreach (Worker extra in _workers.Skip(count).ToList())
            {
                _workers.Remove(extra);
                extra.IsRetired = true;
                _ = RetireAsync(extra);
            }
        }
    }

    private WorkerSlot CreateSlot(WorkerPlan plan, int index, bool isFirst) =>
        OperatingSystem.IsWindows() ? PipeSlot.Create(plan.Pool, index, isFirst)
        : _listener is not null ? new SocketSlot(index, _listener)
        : new ManagerSlot();

    /// <summary>Starts one worker after another in the same slot.</summary>
    private async Task RunAsync(Worker worker)
    {
        int failures = 0;
        bool isWaitedFor = false;
        while (!_stop.IsCancellationRequested && (!worker.IsRetired || isWaitedFor))
        {
            WorkerPlan plan = _plan;
            long began = Environment.TickCount64;
            string? problem;
            LogEvent kind;
            try
            {
                ChildProcess child = worker.Slot.Start(plan, _output.ClientSafePipeHandle);
                Interlocked.Increment(ref _started);
                lock (_lock)
                {
                    worker.IsAsked = false;
                    worker.Plan = plan;
                    worker.Child = child;
                }

                int code = await child.Exited.ConfigureAwait(false);
                lock (_lock)
                {
                    worker.Child = null;
                }

                child.Dispose();
                bool crashed = code != 0 && !worker.IsAsked;
                SlotState state = worker.Slot.Recover(code != 0);
                isWaitedFor = state == SlotState.Waiting;
                worker.ServesUntil = isWaitedFor ? Environment.TickCount64 + (long)ServeTime.TotalMilliseconds : 0;
                kind = LogEvent.WorkerCrashed;
                problem = crashed ? $"worker {child.Id} ended with code {Describe(code)}"
                    : state == SlotState.Unused && !worker.IsAsked ? $"worker {child.Id} ended without serving a request"
                    : null;
                Interlocked.Add(ref _crashes, problem is null ? 0 : 1);
            }
            catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException)
            {
                kind = LogEvent.WorkerNotStarted;
                problem = $"cannot start \"{plan.Php.Path}\": {e.Message}";
            }

            if (problem is null)
            {
                failures = 0;
                continue;
            }

            // A program that cannot run must not be started thousands of times.
            failures = Environment.TickCount64 - began > GoodTime.TotalMilliseconds ? 1 : failures + 1;
            worker.Failures++;
            TimeSpan delay = FirstDelay * Math.Pow(2, Math.Min(failures - 1, 10));
            delay = delay < LongestDelay ? delay : LongestDelay;
            _log.Write(LogLevel.Error, kind, $"{problem}; the next one starts in {delay.TotalSeconds:0.##} s");
            try
            {
                await Task.Delay(delay, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The pool stops.
            }
        }
    }

    /// <summary>Waits until a worker of the new plan runs in this slot. Returns false if it does not stay alive.</summary>
    private async Task<bool> ReplaceAsync(Worker worker, WorkerPlan plan)
    {
        ChildProcess? old;
        lock (_lock)
        {
            old = worker.Child;
        }

        if (old is not null && worker.Slot.TryReload(plan, old))
        {
            await Task.Delay(StartTime).ConfigureAwait(false);
            return !old.Exited.IsCompleted;
        }

        int failures = worker.Failures;
        long end = Environment.TickCount64 + (long)DrainTime.TotalMilliseconds;
        while (!_stop.IsCancellationRequested)
        {
            ChildProcess? now;
            lock (_lock)
            {
                now = worker.Plan == plan ? worker.Child : null;
            }

            if (worker.Failures > failures)
            {
                return false;
            }

            if (now is not null)
            {
                await Task.WhenAny(now.Exited, Task.Delay(StartTime)).ConfigureAwait(false);
                return !now.Exited.IsCompleted || now.Exited.Result == 0;
            }

            if (Environment.TickCount64 < end)
            {
                AskToEnd(worker);
            }
            else
            {
                Kill(worker);
            }

            await Task.WhenAny(old?.Exited ?? Task.CompletedTask, Task.Delay(500)).ConfigureAwait(false);
            await Task.Delay(10).ConfigureAwait(false);
        }

        return true;
    }

    private async Task RetireAsync(Worker worker)
    {
        long end = Environment.TickCount64 + (long)DrainTime.TotalMilliseconds;
        while (!worker.Done.IsCompleted)
        {
            if (Environment.TickCount64 < end)
            {
                AskToEnd(worker);
            }
            else
            {
                Kill(worker);
            }

            await Task.WhenAny(worker.Done, Task.Delay(500)).ConfigureAwait(false);
        }

        worker.Slot.Dispose();
    }

    private void AskToEnd(Worker worker)
    {
        lock (_lock)
        {
            if (worker.Child is { } child && Environment.TickCount64 >= worker.ServesUntil)
            {
                worker.IsAsked = true;
                worker.Slot.AskToEnd(child);
            }
        }
    }

    private void Kill(Worker worker)
    {
        lock (_lock)
        {
            worker.IsAsked = true;
            worker.Child?.Kill();
        }
    }

    /// <summary>Copies what PHP writes outside of requests, for example about extensions it cannot load, to the log.</summary>
    private void ReadOutput()
    {
        const int MaxLine = 4096;
        byte[] buffer = new byte[MaxLine];
        var line = new List<byte>();
        try
        {
            while (_output.Read(buffer) is > 0 and int count)
            {
                foreach (byte b in buffer.AsSpan(0, count))
                {
                    if (b != '\n' && line.Count < MaxLine)
                    {
                        line.Add(b);
                        continue;
                    }

                    string text = Encoding.UTF8.GetString([.. line]).Trim();
                    line.Clear();
                    if (text.Length > 0)
                    {
                        _log.Write(LogLevel.Warning, LogEvent.WorkerMessage, $"PHP: {text}");
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The pool is closed.
        }
    }

    private static string Describe(int code) =>
        OperatingSystem.IsWindows() && code < 0 ? $"0x{code:X8}"
        : !OperatingSystem.IsWindows() && code > 128 ? $"{code} (signal {code - 128})"
        : $"{code}";

    /// <summary>The lock protects everything that changes, except the number of failures.</summary>
    private sealed class Worker(WorkerSlot slot)
    {
        private volatile int _failures;

        public WorkerSlot Slot { get; } = slot;

        public Task Done { get; set; } = Task.CompletedTask;

        public ChildProcess? Child { get; set; }

        /// <summary>What <see cref="Child"/> was started with.</summary>
        public WorkerPlan? Plan { get; set; }

        /// <summary>Whether the child was asked to end, so that its exit code means nothing.</summary>
        public bool IsAsked { get; set; }

        /// <summary>Until then it must not be asked to end, because it was started for a client that waits.</summary>
        public long ServesUntil { get; set; }

        public volatile bool IsRetired;

        public int Failures
        {
            get => _failures;
            set => _failures = value;
        }
    }
}
