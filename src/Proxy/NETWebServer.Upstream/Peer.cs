using System.Net;
using System.Text;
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
    }

    public UpstreamGroup Group { get; }

    public UpstreamServer Server { get; }

    public EndPoint Address { get; }

    /// <summary>The address as text, for logs.</summary>
    public ReadOnlyMemory<byte> Name { get; }

    /// <summary>Requests in progress.</summary>
    internal int Active { get; set; }

    internal int CurrentWeight { get; set; }

    /// <summary>Lower than the configured weight for a while after failures.</summary>
    internal int EffectiveWeight { get; set; }

    internal int Fails { get; set; }

    /// <summary>When it last failed.</summary>
    internal long FailedAt { get; set; }

    /// <summary>When it last failed, or was last tried after that.</summary>
    internal long CheckedAt { get; set; }

    internal long Requests { get; set; }

    internal long Failures { get; set; }

    /// <summary>Whether the name no longer leads to this address.</summary>
    internal bool IsRemoved { get; set; }

    /// <summary>Takes a waiting connection that can be used for these settings, or returns null.</summary>
    public UpstreamConnection? TryTake(TlsClient? tls, string tlsName, Func<Transport, Translator>? wrap = null) =>
        Group.TryTake(this, tls, tlsName, wrap);

    /// <summary>Opens a new connection.</summary>
    /// <param name="tls">For TLS, or null.</param>
    /// <param name="tlsName">The name that the certificate must be for.</param>
    /// <param name="timeoutMs">For everything until a request can be sent.</param>
    /// <param name="wrap">
    /// For servers that do not speak HTTP: translates between their protocol and the CGI form of a
    /// response. The same function must be given to <see cref="TryTake"/>.
    /// </param>
    public ValueTask<ConnectResult> ConnectAsync(TlsClient? tls, string tlsName, long timeoutMs, Func<Transport, Translator>? wrap = null) =>
        UpstreamConnection.OpenAsync(this, Group.Services, tls, tlsName, timeoutMs, wrap);
}
