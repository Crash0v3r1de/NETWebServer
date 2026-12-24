using NETWebServer.Core;
using NETWebServer.Logging;
using NETWebServer.Net;
using NETWebServer.Net.Tls;

namespace NETWebServer.Http.Server;

/// <summary>What all connections on one listener share.</summary>
public sealed class Http1Endpoint
{
    public Http1Endpoint(
        HttpListenerSettings settings, RequestPipeline pipeline, HttpServices services, TimerWheel timers, string productVersion)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(services);
        Settings = settings;
        Pipeline = pipeline;
        Services = services;
        Timers = timers;
        _tls = new TlsEndpoint(name => Settings.FindTls(name), services.Handshakes, services.Budget);
        ServerHeader = System.Text.Encoding.ASCII.GetBytes($"Server: NETWebServer/{productVersion}\r\n");
        Exchanges = new ObjectPool<Http1Exchange>(() => new Http1Exchange(settings.DefaultServer.MaxHeaders));
    }

    public HttpListenerSettings Settings { get; }

    /// <summary>The TLS part of the listener. It chooses certificates by the names in the current settings.</summary>
    private readonly TlsEndpoint _tls;

    internal RequestPipeline Pipeline { get; }

    internal BufferPool Buffers => Services.Buffers;

    internal HttpServices Services { get; }

    internal TimerWheel Timers { get; }

    internal ErrorLog Log => Services.Log;

    internal ObjectPool<Http1Exchange> Exchanges { get; }

    internal DateHeader Date { get; } = new();

    internal byte[] ServerHeader { get; }

    public Connection Create(Transport transport) =>
        new Http1Connection(this, Settings.IsSsl ? new TlsTransport(transport, _tls) : transport);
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
