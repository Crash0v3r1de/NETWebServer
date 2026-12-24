using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using NETWebServer.Bench.Report;

namespace NETWebServer.Bench.Runner.Load;

/// <summary>
/// The built-in load client, for what the external tools cannot do: pipelining, mixed requests,
/// chunked uploads, a changing rate, and latency over time. Results from it are marked "raw".
/// </summary>
/// <remarks>
/// <para>
/// Each thread owns some of the connections and does everything for them itself: it sends requests at
/// their planned times and asks its busy connections for answers in between, without ever sleeping.
/// An earlier version waited for answers through the thread pool. Its own pauses of up to 80 ms then
/// appeared as latency of the engine, and more so for engines that answered quickly.
/// </para>
/// <para>
/// With a rate, latency counts from the planned time. If every connection is busy, the request waits
/// and that wait is counted.
/// </para>
/// </remarks>
internal sealed class RawClient(RawJob job)
{
    /// <summary>Result name for how late requests were handed out because of this client, not the server.</summary>
    public const string LateStart = "send_delay_p99_ms";

    /// <summary>Above this, the client is a part of the latency it measures.</summary>
    public const double LateStartLimitMs = 1;

    /// <summary>
    /// Result name for the share of its time the busiest thread spent on sending and reading. The rest
    /// went into asking for answers that were not there yet, so processor use says nothing about this client.
    /// </summary>
    public const string WorkShare = "client_work_share";

    /// <summary>How many requests per second one thread handles. Sending can take 50 us on Windows.</summary>
    private const int RatePerLane = 8_000;

    /// <summary>After this many connections without a look at the clock, a planned request could be late.</summary>
    private const int PollsPerClockCheck = 4;

    private static readonly long Timeout = 10 * Stopwatch.Frequency;

    private readonly RawJob _job = job;
    private readonly LatencyHistogram _latency = new();
    private readonly LatencyHistogram _connect = new();
    private readonly LatencyHistogram _late = new();
    private readonly LatencyHistogram[] _slots =
        [.. Enumerable.Range(0, job.SlotLength > TimeSpan.Zero ? (int)(job.Total / job.SlotLength) + 1 : 0).Select(_ => new LatencyHistogram())];

    private readonly ConcurrentDictionary<string, int> _errorTexts = new();
    private long _start;
    private long _end;
    private long _good;
    private long _errors;

    /// <summary>Latency in equal parts of the run, when the job has a slot length.</summary>
    public IReadOnlyList<LatencyHistogram> Slots => _slots;

    public async Task<LoadResult> RunAsync(CancellationToken stop)
    {
        // Some processors stay free for the engine, when it runs on the same machine, and for the system.
        int own = Environment.ProcessorCount - _job.EngineProcessors;
        int most = Math.Min(Math.Max(1, Math.Min(own, Environment.ProcessorCount * 3 / 4)), _job.Connections);
        double rate = _job.Phases.Max(p => p.Rate);
        int count = rate > 0 ? Math.Clamp((int)Math.Ceiling(rate / RatePerLane), 1, most) : most;
        var clients = new List<Client>();
        for (int i = 0; i < _job.Connections; i++)
        {
            clients.Add(new Client(this));
        }

        List<Lane> lanes;
        try
        {
            if (!_job.NewConnections)
            {
                await Parallel.ForEachAsync(
                    clients,
                    new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = stop },
                    (c, _) =>
                    {
                        c.Open();
                        return ValueTask.CompletedTask;
                    });
            }

            _start = Stopwatch.GetTimestamp();
            _end = _start + Ticks(_job.Total);
            lanes = [.. Enumerable.Range(0, count).Select(i => new Lane(this, [.. clients.Where((_, c) => c % count == i)], i, count))];
            await Task.WhenAll(lanes.Select(lane =>
                Task.Factory.StartNew(() => lane.Run(stop), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
            stop.ThrowIfCancellationRequested();
        }
        finally
        {
            clients.ForEach(c => c.Dispose());
        }

        var metrics = new Dictionary<string, double>();
        if (_latency.Count > 0)
        {
            metrics[Metric.P50.Name] = _latency.PercentileMs(50);
            metrics[Metric.P90.Name] = _latency.PercentileMs(90);
            metrics[Metric.P99.Name] = _latency.PercentileMs(99);
            metrics[Metric.P999.Name] = _latency.PercentileMs(99.9);
            metrics[Metric.Max.Name] = _latency.MaxMs;
        }

        if (_late.Count > 0)
        {
            metrics[LateStart] = _late.PercentileMs(99);
        }

        metrics[WorkShare] = lanes.Max(lane => (double)lane.WorkTicks) / Ticks(_job.Total);
        if (_connect.Count > 0)
        {
            metrics[Metric.Connect.Name] = _connect.PercentileMs(50);
        }

        return new LoadResult(LoadResult.Raw, Interlocked.Read(ref _good), Interlocked.Read(ref _errors), _job.Total.TotalSeconds, _latency.ToCsv())
        {
            Metrics = metrics,
            ErrorText = string.Join("; ", _errorTexts.OrderByDescending(e => e.Value).Take(3).Select(e => $"{e.Value} x {e.Key}")),
        };
    }

    private static long Ticks(TimeSpan time) => (long)(time.TotalSeconds * Stopwatch.Frequency);

    private void Failed(string text)
    {
        Interlocked.Increment(ref _errors);
        _errorTexts.AddOrUpdate(text, 1, (_, n) => n + 1);
    }

    private void Record(long planned, long now)
    {
        _latency.Record(now - planned);
        if (_slots.Length > 0)
        {
            // By planned time: a delay belongs to the moment the user pressed the key.
            int slot = (int)((planned - _start) / Ticks(_job.SlotLength));
            _slots[Math.Clamp(slot, 0, _slots.Length - 1)].Record(now - planned);
        }
    }

    /// <summary>A thread with its own connections, which no other thread touches while it runs.</summary>
    private sealed class Lane(RawClient owner, Client[] clients, int index, int lanes)
    {
        // First in, first out, so that every connection is used, also at a low rate.
        private readonly Queue<Client> _idle = new(clients);
        private readonly List<Client> _busy = new(clients.Length);
        private readonly Queue<long> _waiting = new();
        private readonly bool _paced = owner._job.Phases[0].Rate > 0;
        private int _phase = -1;
        private double _planned = owner._start;
        private double _phaseEnd = owner._start;
        private double _gap;

        public long WorkTicks { get; private set; }

        public void Run(CancellationToken stop)
        {
            if (owner._job.EngineProcessors is > 0 and int taken && taken < Environment.ProcessorCount)
            {
                // The system would sometimes put this thread, which never sleeps, on a processor of the engine.
                ThreadProcessor.Choose(taken + index % (Environment.ProcessorCount - taken));
            }

            if (_paced)
            {
                NextPhase();

                // Lanes take turns, so together they keep an even pace.
                _planned += _gap * index / lanes;
            }

            int next = 0;
            long timeoutCheck = owner._start + Stopwatch.Frequency;
            while (!stop.IsCancellationRequested)
            {
                long now = Stopwatch.GetTimestamp();
                if (now < owner._end)
                {
                    StartDue(now);
                }
                else if (_busy.Count == 0 || now > owner._end + Stopwatch.Frequency)
                {
                    // Requests on the way got a moment to finish, so that slow ones are counted.
                    break;
                }

                if (now > timeoutCheck)
                {
                    timeoutCheck = now + Stopwatch.Frequency;
                    _busy.ForEach(c => c.FailIfOlder(now - Timeout));
                }

                if (_busy.Count == 0)
                {
                    Thread.SpinWait(20);
                    continue;
                }

                for (int i = 0; i < PollsPerClockCheck && _busy.Count > 0; i++)
                {
                    next = next < _busy.Count ? next : 0;
                    Client client = _busy[next];
                    long before = Stopwatch.GetTimestamp();
                    if (client.Continue())
                    {
                        WorkTicks += Stopwatch.GetTimestamp() - before;
                    }

                    if (client.Busy)
                    {
                        next++;
                    }
                    else
                    {
                        _busy[next] = _busy[^1];
                        _busy.RemoveAt(_busy.Count - 1);
                        _idle.Enqueue(client);
                    }
                }
            }

            // Requests that never got a connection are delays too, at least until the end of the run.
            for (long now = owner._end; _paced && Due(now);)
            {
                _waiting.Enqueue((long)_planned);
                _planned += _gap;
            }

            while (_waiting.TryDequeue(out long planned))
            {
                owner.Record(planned, Math.Max(owner._end, planned));
            }
        }

        private void StartDue(long now)
        {
            if (!_paced)
            {
                // Each at most once: a client whose request fails at once is free again at once.
                for (int i = _idle.Count; i > 0; i--)
                {
                    Start(_idle.Dequeue(), Stopwatch.GetTimestamp());
                }

                return;
            }

            while (Due(now))
            {
                owner._late.Record(now - (long)_planned);
                _waiting.Enqueue((long)_planned);
                _planned += _gap;
                StartWaiting();
                now = Stopwatch.GetTimestamp();
            }

            StartWaiting();
        }

        private void StartWaiting()
        {
            while (_idle.Count > 0 && _waiting.TryDequeue(out long planned))
            {
                Start(_idle.Dequeue(), planned);
            }
        }

        private void Start(Client client, long planned)
        {
            long before = Stopwatch.GetTimestamp();
            client.Start(planned);
            WorkTicks += Stopwatch.GetTimestamp() - before;
            if (client.Busy)
            {
                _busy.Add(client);
            }
            else
            {
                _idle.Enqueue(client);
            }
        }

        /// <summary>Whether the next request should have been sent by now.</summary>
        private bool Due(long now)
        {
            while (_planned >= _phaseEnd)
            {
                if (!NextPhase())
                {
                    return false;
                }
            }

            return _planned <= now;
        }

        private bool NextPhase()
        {
            RawPhase[] phases = owner._job.Phases;
            if (_phase + 1 >= phases.Length)
            {
                return false;
            }

            RawPhase phase = phases[++_phase];
            _phaseEnd += phase.Length.TotalSeconds * Stopwatch.Frequency;
            _gap = Stopwatch.Frequency * lanes / phase.Rate;
            return true;
        }
    }

    /// <summary>One connection and the request on it. No method here waits.</summary>
    private sealed class Client(RawClient owner) : IDisposable
    {
        private readonly RawConnection _connection = new(owner._job.Server);
        private byte[] _request = [];
        private int _sent;
        private int _answers;
        private int _next;
        private long _planned;
        private long _started;
        private long _connectStarted;
        private Task? _connecting;

        public bool Busy { get; private set; }

        /// <summary>Connects and waits for it. Only before the run.</summary>
        public void Open()
        {
            long before = Stopwatch.GetTimestamp();
            _connection.Connect();
            owner._connect.Record(Stopwatch.GetTimestamp() - before);
        }

        public void Start(long planned)
        {
            byte[][] requests = owner._job.Requests;
            _request = requests[_next++ % requests.Length];
            _sent = 0;
            _answers = owner._job.Pipeline;
            _planned = planned;
            _started = Stopwatch.GetTimestamp();
            Busy = true;
            if (!_connection.IsOpen)
            {
                _connectStarted = _started;
                _connecting = _connection.ConnectAsync().AsTask();
            }

            Continue();
        }

        /// <summary>Does what is possible now: connect, send, or read answers. Returns false if nothing was.</summary>
        public bool Continue()
        {
            int answers = _answers;
            try
            {
                if (_connecting is { } connecting)
                {
                    if (!connecting.IsCompleted)
                    {
                        return false;
                    }

                    _connecting = null;
                    connecting.GetAwaiter().GetResult();
                    _connection.StopWaiting();
                    owner._connect.Record(Stopwatch.GetTimestamp() - _connectStarted);
                }

                if (_sent < _request.Length)
                {
                    // The answer cannot be there yet, so the next look at this connection reads it.
                    int sent = _connection.TrySend(_request.AsSpan(_sent));
                    _sent += sent;
                    return sent > 0;
                }

                while (_answers > 0)
                {
                    int status = _connection.TryReadResponse();
                    if (status == 0)
                    {
                        return _answers < answers;
                    }

                    _answers--;
                    if (status == 200)
                    {
                        Interlocked.Increment(ref owner._good);
                        owner.Record(_planned, Stopwatch.GetTimestamp());
                    }
                    else
                    {
                        owner.Failed($"status {status}");
                    }
                }

                if (owner._job.NewConnections)
                {
                    _connection.Close();
                }

                Busy = false;
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
            {
                Fail(e is SocketException s ? $"socket error {s.SocketErrorCode}" : e.Message);
            }

            return true;
        }

        public void FailIfOlder(long limit)
        {
            if (Busy && _started < limit)
            {
                Fail("no answer in time");
            }
        }

        public void Dispose() => _connection.Dispose();

        private void Fail(string text)
        {
            // A connection attempt that is given up still ends later. Its error is of no interest then.
            _connecting?.ContinueWith(
                static (t, c) =>
                {
                    _ = t.Exception;
                    ((RawConnection)c!).Close();
                },
                _connection,
                TaskScheduler.Default);
            _connecting = null;
            _connection.Close();
            owner.Failed(text);
            Busy = false;
        }
    }
}

/// <summary>A part of a run with a constant rate. A rate of 0 means as fast as the answers come.</summary>
internal readonly record struct RawPhase(TimeSpan Length, double Rate);

/// <param name="Server">Where to connect.</param>
/// <param name="Requests">Complete requests, sent in turn. With pipelining, each holds several.</param>
/// <param name="Connections">How many connections to use.</param>
/// <param name="Phases">Rates over time.</param>
internal sealed record RawJob(IPEndPoint Server, byte[][] Requests, int Connections, RawPhase[] Phases)
{
    public int Pipeline { get; init; } = 1;

    public bool NewConnections { get; init; }

    /// <inheritdoc cref="LoadJob.EngineProcessors"/>
    public int EngineProcessors { get; init; }

    /// <summary>When set, latency is also kept for each part of the run of this length.</summary>
    public TimeSpan SlotLength { get; init; }

    public TimeSpan Total => Phases.Aggregate(TimeSpan.Zero, (sum, p) => sum + p.Length);

    public static RawJob From(LoadJob job, IPEndPoint server)
    {
        byte[] request = job.Request.ToBytes(server.ToString(), job.BodyBytes, job.Chunked, job.NewConnections);
        byte[] batch = [.. Enumerable.Repeat(request, job.Pipeline).SelectMany(r => r)];
        return new RawJob(server, [batch], job.Connections, [new RawPhase(job.Duration, job.Rate)])
        {
            Pipeline = job.Pipeline,
            NewConnections = job.NewConnections,
            EngineProcessors = job.EngineProcessors,
        };
    }
}
