using NETWebServer.Core;
using NETWebServer.Logging;
using NETWebServer.Net;
using NETWebServer.Net.Tls;

namespace NETWebServer.Http.Server;

/// <summary>What all connections on one listener share.</summary>
public sealed class Http1Endpoint
{
    private ListenerState _current;
    private volatile bool _closed;

    public Http1Endpoint(
        HttpListenerSettings settings, RequestPipeline pipeline, HttpServices services, TimerWheel timers, string productVersion)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(services);
        Pipeline = pipeline;
        Services = services;
        Timers = timers;
        ServerHeader = System.Text.Encoding.ASCII.GetBytes($"Server: NETWebServer/{productVersion}\r\n");
        _current = new ListenerState(settings, services, null);
    }

    /// <summary>The settings for the next request. Each request keeps the ones it started with.</summary>
    internal ListenerState Current => Volatile.Read(ref _current);

    /// <summary>Whether the listener is gone, so that its connections must end after their current request.</summary>
    internal bool IsClosed => _closed;

    internal RequestPipeline Pipeline { get; }

    internal BufferPool Buffers => Services.Buffers;

    internal HttpServices Services { get; }

    internal TimerWheel Timers { get; }

    internal ErrorLog Log => Services.Log;

    internal DateHeader Date { get; } = new();

    internal byte[] ServerHeader { get; }

    public Connection Create(Transport transport) => new Http1Connection(this, transport);

    /// <summary>
    /// Uses other settings from the next request on. Call <see cref="ConnectionTable.SettingsChanged"/>
    /// afterwards, and free the old settings once <see cref="ConnectionTable.CollectSettingsInUse"/>
    /// does not return them any more.
    /// </summary>
    public void Update(HttpListenerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        // A full fence: the search for users of the old settings must come after this is visible.
        Interlocked.Exchange(ref _current, new ListenerState(settings, Services, _current));
    }

    /// <summary>Call this when the listener has been removed, and then <see cref="ConnectionTable.SettingsChanged"/>.</summary>
    public void Close() => _closed = true;
}

/// <summary>The settings of a listener at one time, and what is made for them.</summary>
internal sealed class ListenerState
{
    public ListenerState(HttpListenerSettings settings, HttpServices services, ListenerState? previous)
    {
        Settings = settings;
        Tls = settings.IsSsl ? new TlsEndpoint(settings.FindTls, services.Handshakes, services.Budget) : null;

        // Exchanges have room for a certain number of headers and nothing else from the settings.
        int maxHeaders = settings.DefaultServer.MaxHeaders;
        Exchanges = previous?.Settings.DefaultServer.MaxHeaders == maxHeaders
            ? previous.Exchanges
            : new ObjectPool<Http1Exchange>(() => new Http1Exchange(maxHeaders));
        Http2Exchanges = previous?.Settings.DefaultServer.MaxHeaders == maxHeaders
            ? previous.Http2Exchanges
            : new ObjectPool<Http2Exchange>(() => new Http2Exchange(maxHeaders));
    }

    public HttpListenerSettings Settings { get; }

    /// <summary>The TLS part, or null for plain connections.</summary>
    public TlsEndpoint? Tls { get; }

    public ObjectPool<Http1Exchange> Exchanges { get; }

    public ObjectPool<Http2Exchange> Http2Exchanges { get; }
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
