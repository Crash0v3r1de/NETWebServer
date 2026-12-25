using System.Globalization;
using NETWebServer.Http;
using NETWebServer.Net;

namespace NETWebServer.StreamProxy;

/// <summary>What all sessions on one listener share.</summary>
public sealed class StreamEndpoint
{
    private StreamListenerSettings _current;

    public StreamEndpoint(StreamListenerSettings settings, HttpServices services, StreamMetrics metrics)
    {
        _current = settings;
        Services = services;
        Metrics = metrics;
    }

    /// <summary>The settings for the next session. Each session keeps the ones it started with.</summary>
    internal StreamListenerSettings Current => Volatile.Read(ref _current);

    internal HttpServices Services { get; }

    internal StreamMetrics Metrics { get; }

    public Connection Create(Transport transport) => new StreamSession(this, transport);

    /// <summary>Uses other settings for new sessions.</summary>
    public void Update(StreamListenerSettings settings) =>

        // A full fence: the search for users of the old settings must come after this is visible.
        Interlocked.Exchange(ref _current, settings);
}

/// <summary>Counts what happens to TCP sessions since the server started.</summary>
public sealed class StreamMetrics
{
    private static readonly int[] Statuses = [200, 400, 403, 500, 502, 503];

    private readonly long[] _sessions = new long[Statuses.Length];
    private long _received;
    private long _sent;
    private int _active;

    internal void Begin() => Interlocked.Increment(ref _active);

    internal void End(StreamSession session)
    {
        Interlocked.Decrement(ref _active);
        Interlocked.Increment(ref _sessions[Math.Max(Array.IndexOf(Statuses, session.Status), 0)]);
        Interlocked.Add(ref _received, session.Received);
        Interlocked.Add(ref _sent, session.Sent);
    }

    public void Write(MetricsText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        text.Single("stream_active_sessions", "gauge", "Open TCP sessions.", Volatile.Read(ref _active));
        text.Begin("stream_sessions_total", "counter", "Finished TCP sessions by status.");
        for (int i = 0; i < Statuses.Length; i++)
        {
            text.Add(Interlocked.Read(ref _sessions[i]), ("status", Statuses[i].ToString(CultureInfo.InvariantCulture)));
        }

        text.Single("stream_received_bytes_total", "counter", "Bytes that clients have sent in TCP sessions.", Interlocked.Read(ref _received));
        text.Single("stream_sent_bytes_total", "counter", "Bytes sent to clients in TCP sessions.", Interlocked.Read(ref _sent));
    }
}
