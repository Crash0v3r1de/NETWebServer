using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using NETWebServer.Core;
using NETWebServer.Net;
using NETWebServer.Net.Tls;

namespace NETWebServer.Upstream;

/// <summary>One address of a server, with what is known about its health. The group's lock protects everything that changes.</summary>
public sealed class Peer
{
    internal readonly List<UpstreamConnection> Idle = [];

    internal Peer(UpstreamGroup group, UpstreamServer server, EndPoint address)
    {
        Group = group;
        Server = server;
        Address = address;
        Name = Encoding.UTF8.GetBytes(address is System.Net.Sockets.UnixDomainSocketEndPoint ? $"unix:{address}" : address.ToString()!);
        EffectiveWeight = server.Weight;
        IsHealthy = group.Settings.HealthCheck?.IsMandatory != true;
        Errors = group.Settings.Breaker is { } breaker ? new RateWindow(breaker.Window) : null;
        if (group.Settings.IsSticky)
        {
            // Keyed, so that clients can neither make one nor test which address is behind it.
            byte[] proof = HMACSHA256.HashData((group.Settings.StickyKey ?? group.Services.Secret).Span, Encoding.UTF8.GetBytes($"sticky\n{group.Name}\n{address}"));
            Token = Encoding.ASCII.GetBytes(Base64Url.EncodeToString(proof.AsSpan(0, 16)));
        }
    }

    public UpstreamGroup Group { get; }

    public UpstreamServer Server { get; }

    public EndPoint Address { get; }

    /// <summary>The address as text, for logs.</summary>
    public ReadOnlyMemory<byte> Name { get; }

    /// <summary>What a client shows to be sent here again. Empty if the group does not do that.</summary>
    public ReadOnlyMemory<byte> Token { get; }

    /// <summary>Requests in progress.</summary>
    internal int Active { get; set; }

    internal long CurrentWeight { get; set; }

    /// <summary>Lower than the configured weight for a while after failures.</summary>
    internal int EffectiveWeight { get; set; }

    internal int Fails { get; set; }

    /// <summary>When it last failed.</summary>
    internal long FailedAt { get; set; }

    /// <summary>When it last failed, or was last tried after that.</summary>
    internal long CheckedAt { get; set; }

    internal long Requests { get; set; }

    internal long Failures { get; set; }

    /// <summary>When its share of requests began to grow, or zero if it has all of it.</summary>
    internal long RampStart { get; set; }

    // --- Health checks ---

    internal bool IsHealthy { get; set; }

    /// <summary>Whether the result of a health check is known. Only a mandatory one can begin badly, and must then be told once.</summary>
    internal bool IsChecked { get; set; }

    /// <summary>Checks in a row that say something else than <see cref="IsHealthy"/>.</summary>
    internal int OppositeChecks { get; set; }

    // --- Circuit breaker ---

    internal RateWindow? Errors { get; }

    /// <summary>Whether it gets no requests, except one at a time after <see cref="OpenUntil"/> to see if it works again.</summary>
    internal bool IsOpen { get; set; }

    internal long OpenUntil { get; set; }

    internal bool HasTrial { get; set; }

    /// <summary>How often in a row the breaker has opened.</summary>
    internal int Openings { get; set; }

    internal long ClosedAt { get; set; }

    // --- Response time ---

    /// <summary>A moving average in milliseconds, or negative if nothing is known.</summary>
    internal double AverageMs { get; set; } = -1;

    internal long MeasuredAt { get; set; }

    /// <summary>Whether the name no longer leads to this address.</summary>
    internal bool IsRemoved { get; set; }

    /// <summary>Takes a waiting connection that can be used for these settings, or returns null.</summary>
    public UpstreamConnection? TryTake(TlsClient? tls, string tlsName, Func<Transport, BufferPool, Translator>? wrap = null) =>
        Group.TryTake(this, tls, tlsName, wrap);

    /// <summary>Opens a new connection.</summary>
    /// <param name="tls">For TLS, or null.</param>
    /// <param name="tlsName">The name that the certificate must be for.</param>
    /// <param name="timeoutMs">For everything until a request can be sent.</param>
    /// <param name="wrap">
    /// For servers that do not speak HTTP: translates between their protocol and the CGI form of a
    /// response. The same function must be given to <see cref="TryTake"/>.
    /// </param>
    /// <param name="preface">Sent before everything else, also before the TLS handshake.</param>
    public ValueTask<ConnectResult> ConnectAsync(
        TlsClient? tls, string tlsName, long timeoutMs, Func<Transport, BufferPool, Translator>? wrap = null, ReadOnlyMemory<byte> preface = default) =>
        UpstreamConnection.OpenAsync(this, Group.Services, tls, tlsName, timeoutMs, wrap, preface: preface);
}
