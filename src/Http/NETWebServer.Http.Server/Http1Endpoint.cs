using NETWebServer.Core;
using NETWebServer.Logging;
using NETWebServer.Net;

namespace NETWebServer.Http.Server;

/// <summary>What all connections on one listener share.</summary>
public sealed class Http1Endpoint
{
    public Http1Endpoint(
        HttpListenerSettings settings, RequestPipeline pipeline, BufferPool buffers, MemoryBudget budget, TimerWheel timers, ErrorLog log, string productVersion)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Settings = settings;
        Pipeline = pipeline;
        Buffers = buffers;
        Services = new HttpServices(buffers, budget, log);
        Timers = timers;
        Log = log;
        ServerHeader = System.Text.Encoding.ASCII.GetBytes($"Server: NETWebServer/{productVersion}\r\n");
        Exchanges = new ObjectPool<Http1Exchange>(() => new Http1Exchange(settings.DefaultServer.MaxHeaders));
    }

    public HttpListenerSettings Settings { get; }

    internal RequestPipeline Pipeline { get; }

    internal BufferPool Buffers { get; }

    internal HttpServices Services { get; }

    internal TimerWheel Timers { get; }

    internal ErrorLog Log { get; }

    internal ObjectPool<Http1Exchange> Exchanges { get; }

    internal DateHeader Date { get; } = new();

    internal byte[] ServerHeader { get; }

    public Connection Create(Transport transport) => new Http1Connection(this, transport);
}

/// <summary>The Date header, formatted at most once per second.</summary>
internal sealed class DateHeader
{
    private volatile Entry _current = new(-1, []);

    public ReadOnlySpan<byte> Bytes
    {
        get
        {
            long second = Environment.TickCount64 / 1000;
            Entry current = _current;
            if (current.Second != second)
            {
                // Two threads may both do this. The results are equal, so either may stay.
                _current = current = new Entry(second, System.Text.Encoding.ASCII.GetBytes($"Date: {DateTime.UtcNow:R}\r\n"));
            }

            return current.Bytes;
        }
    }

    private sealed record Entry(long Second, byte[] Bytes);
}
