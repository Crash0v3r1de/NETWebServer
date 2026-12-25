using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using NETWebServer.Protocols.Dns;

namespace NETWebServer.Upstream;

/// <summary>The result of looking up a name.</summary>
/// <param name="Addresses">Empty if there is an error.</param>
/// <param name="ValidFor">When to ask again.</param>
/// <param name="Error">What went wrong, or null.</param>
public sealed record ResolvedName(IReadOnlyList<IPAddress> Addresses, TimeSpan ValidFor, string? Error);

public interface INameResolver
{
    /// <summary>Looks up a name. It does not throw; problems are part of the result.</summary>
    Task<ResolvedName> ResolveAsync(string name);
}

/// <summary>Uses the operating system, including its hosts file. It does not tell how long an answer is valid.</summary>
public sealed class SystemResolver : INameResolver
{
    private static readonly TimeSpan ValidFor = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(5);

    public async Task<ResolvedName> ResolveAsync(string name)
    {
        try
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(name).ConfigureAwait(false);
            return addresses.Length > 0 ? new ResolvedName(addresses, ValidFor, null) : new ResolvedName([], RetryAfter, "it has no address");
        }
        catch (Exception e) when (e is SocketException or ArgumentException)
        {
            return new ResolvedName([], RetryAfter, e.Message);
        }
    }
}

/// <param name="Servers">The DNS servers to ask, in turns.</param>
/// <param name="Timeout">For a whole lookup.</param>
/// <param name="ValidFor">Replaces the time to live in the answers, if set.</param>
/// <param name="UseIPv4">Whether to ask for IPv4 addresses.</param>
/// <param name="UseIPv6">Whether to ask for IPv6 addresses.</param>
public sealed record DnsResolverSettings(IReadOnlyList<IPEndPoint> Servers, TimeSpan Timeout, TimeSpan? ValidFor, bool UseIPv4 = true, bool UseIPv6 = true);

/// <summary>
/// Asks the configured DNS servers itself, because the operating system does not tell how long an
/// answer is valid. Each query has a random ID and a port of its own.
/// </summary>
public sealed class DnsResolver(DnsResolverSettings settings) : INameResolver
{
    private const int MaxLookups = 8;
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MinValid = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxValid = TimeSpan.FromDays(1);

    // An answer can get lost, so the next server is asked before the time is up.
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(2);

    private int _next;

    public async Task<ResolvedName> ResolveAsync(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.TrimEnd('.').Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            // RFC 6761: a DNS server must not decide what this means.
            return new ResolvedName([IPAddress.Loopback], MaxValid, null);
        }

        if (!DnsMessage.IsValidName(name))
        {
            return new ResolvedName([], MaxValid, "it is not a valid name");
        }

        using var timeout = new CancellationTokenSource(settings.Timeout);
        var none = new Lookup([], uint.MaxValue, null);
        Task<Lookup> ipv4 = settings.UseIPv4 ? LookUpAsync(name, DnsRecordType.A, timeout.Token) : Task.FromResult(none);
        Task<Lookup> ipv6 = settings.UseIPv6 ? LookUpAsync(name, DnsRecordType.Aaaa, timeout.Token) : Task.FromResult(none);
        Lookup[] results = await Task.WhenAll(ipv4, ipv6).ConfigureAwait(false);
        List<IPAddress> addresses = [.. results.SelectMany(r => r.Addresses)];
        if (addresses.Count == 0)
        {
            return new ResolvedName([], RetryAfter, results.Select(r => r.Error).FirstOrDefault(e => e is not null) ?? "it has no address");
        }

        TimeSpan valid = settings.ValidFor ?? TimeSpan.FromSeconds(results.Where(r => r.Addresses.Count > 0).Min(r => r.TtlSeconds));
        return new ResolvedName(addresses, valid < MinValid ? MinValid : valid > MaxValid ? MaxValid : valid, null);
    }

    /// <summary>Asks for one type of address and follows aliases that lead to other questions.</summary>
    private async Task<Lookup> LookUpAsync(string name, DnsRecordType type, CancellationToken cancellation)
    {
        uint ttl = uint.MaxValue;
        for (int i = 0; i < MaxLookups; i++)
        {
            DnsAnswer? answer = await AskAsync(name, type, cancellation).ConfigureAwait(false);
            if (answer?.Status != DnsStatus.Ok)
            {
                return new Lookup([], 0, answer?.Status switch
                {
                    null => "no DNS server answered in time",
                    DnsStatus.NoSuchName => "the name does not exist",
                    _ => "the DNS server could not answer",
                });
            }

            ttl = Math.Min(ttl, answer.TtlSeconds);
            if (answer.Alias is null)
            {
                return new Lookup([.. answer.Addresses.Select(a => new IPAddress(a))], ttl, null);
            }

            name = answer.Alias;
        }

        return new Lookup([], 0, "it has too many aliases");
    }

    private async Task<DnsAnswer?> AskAsync(string name, DnsRecordType type, CancellationToken cancellation)
    {
        byte[] query = new byte[DnsMessage.MaxQueryBytes];
        DnsAnswer? failure = null;
        for (int attempt = 0; attempt < Math.Max(3, settings.Servers.Count) && !cancellation.IsCancellationRequested; attempt++)
        {
            IPEndPoint server = settings.Servers[(int)((uint)Interlocked.Increment(ref _next) % (uint)settings.Servers.Count)];
            int length = DnsMessage.WriteQuery(query, (ushort)RandomNumberGenerator.GetInt32(65536), name, type);
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            patience.CancelAfter(AttemptTimeout);
            try
            {
                DnsAnswer answer = await AskByDatagramAsync(server, query.AsMemory(0, length), patience.Token).ConfigureAwait(false);
                if (answer.Status == DnsStatus.Truncated)
                {
                    answer = await AskByStreamAsync(server, query.AsMemory(0, length), patience.Token).ConfigureAwait(false);
                }

                if (answer.Status is DnsStatus.Ok or DnsStatus.NoSuchName)
                {
                    return answer;
                }

                failure = answer;
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException or IOException)
            {
                // Try the next one.
            }
        }

        return failure;
    }

    private static async Task<DnsAnswer> AskByDatagramAsync(IPEndPoint server, ReadOnlyMemory<byte> query, CancellationToken cancellation)
    {
        // A connected socket receives only what comes from the server's address and port.
        using var socket = new Socket(server.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        await socket.ConnectAsync(server, cancellation).ConfigureAwait(false);
        await socket.SendAsync(query, cancellation).ConfigureAwait(false);
        byte[] buffer = new byte[4096];
        while (true)
        {
            int count = await socket.ReceiveAsync(buffer, cancellation).ConfigureAwait(false);
            DnsAnswer answer = DnsMessage.Read(buffer.AsSpan(0, count), query.Span);
            if (answer.Status != DnsStatus.NotOurs)
            {
                return answer;
            }
        }
    }

    private static async Task<DnsAnswer> AskByStreamAsync(IPEndPoint server, ReadOnlyMemory<byte> query, CancellationToken cancellation)
    {
        using var socket = new Socket(server.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(server, cancellation).ConfigureAwait(false);
        using var stream = new NetworkStream(socket);
        byte[] message = new byte[query.Length + 2];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(message, (ushort)query.Length);
        query.CopyTo(message.AsMemory(2));
        await stream.WriteAsync(message, cancellation).ConfigureAwait(false);
        await stream.ReadExactlyAsync(message.AsMemory(0, 2), cancellation).ConfigureAwait(false);
        byte[] answer = new byte[System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(message)];
        await stream.ReadExactlyAsync(answer, cancellation).ConfigureAwait(false);
        return DnsMessage.Read(answer, query.Span);
    }

    private sealed record Lookup(IReadOnlyList<IPAddress> Addresses, uint TtlSeconds, string? Error);
}
