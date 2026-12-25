using NETWebServer.Net.Tls;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Upstream;

/// <summary>Regular requests that find out whether servers work.</summary>
public sealed record HealthCheckSettings
{
    /// <summary>The path to ask for, or null to only open a connection.</summary>
    public string? Uri { get; init; }

    /// <summary>Asks the health service of gRPC about this service, or about the server as a whole if it is empty. Null means HTTP/1.1.</summary>
    public string? GrpcService { get; init; }

    /// <summary>The Host header. Null uses the name of the server.</summary>
    public string? Host { get; init; }

    public TlsClient? Tls { get; init; }

    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The largest random time to add to the interval, so that the checks of many servers spread out.</summary>
    public TimeSpan Jitter { get; init; }

    /// <summary>For the whole check.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Failed checks in a row that make a server unavailable.</summary>
    public int Fails { get; init; } = 1;

    /// <summary>Good checks in a row that make it available again.</summary>
    public int Passes { get; init; } = 1;

    /// <summary>Another port than that of the requests, or zero.</summary>
    public int Port { get; init; }

    /// <summary>Whether a server gets no requests before its first good check.</summary>
    public bool IsMandatory { get; init; }

    /// <summary>What a good answer is. Null accepts every status from 200 to 399.</summary>
    public IHealthRule? Rule { get; init; }
}

/// <summary>Decides whether the answer to a health check is good.</summary>
public interface IHealthRule
{
    bool ReadsBody { get; }

    /// <summary>Returns null if status and headers are good, or what is wrong.</summary>
    string? CheckHead(Http1ResponseParser response, ReadOnlySpan<byte> head);

    /// <summary>The same for the start of the body.</summary>
    string? CheckBody(ReadOnlySpan<byte> body);
}
