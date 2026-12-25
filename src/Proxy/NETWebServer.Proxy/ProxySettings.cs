using System.Text;
using NETWebServer.Core;
using NETWebServer.Http;
using NETWebServer.Net;
using NETWebServer.Net.Tls;
using NETWebServer.Protocols.Http1;
using NETWebServer.Upstream;

namespace NETWebServer.Proxy;

/// <summary>When a request goes to another server after a failure.</summary>
[Flags]
internal enum NextUpstream
{
    None = 0,
    Error = 1,
    Timeout = 2,
    InvalidHeader = 4,
    Http500 = 8,
    Http502 = 16,
    Http503 = 32,
    Http504 = 64,
    Http403 = 128,
    Http404 = 256,
    Http429 = 512,

    /// <summary>Also for requests that the first server may already have acted on.</summary>
    NonIdempotent = 1024,
}

/// <summary>Response headers that act on this server.</summary>
[Flags]
internal enum AccelHeaders
{
    None = 0,
    Redirect = 1,
    Buffering = 2,
}

/// <summary>Replaces the start of a Location header, or what a regular expression finds in it.</summary>
internal sealed record RedirectRule(ByteRegex? Regex, int[] Slots, ValueTemplate? From, ValueTemplate To);

/// <summary>One <c>proxy_set_header</c>.</summary>
internal sealed record SentHeader(byte[] Name, ValueTemplate Value);

/// <summary>Everything the proxy needs to know about one location. Never changes after it is built.</summary>
internal sealed class ProxySettings
{
    /// <summary>The address, if it has no variables.</summary>
    public ProxyTarget? Target { get; init; }

    /// <summary>What is needed for a server that does not speak HTTP, or null.</summary>
    public AppSettings? App { get; init; }

    /// <summary>Whether to speak HTTP/2 with the servers.</summary>
    public bool IsHttp2 { get; init; }

    /// <summary>Whether requests are calls of gRPC: over HTTP/2, with lines after the body, and in both directions at once.</summary>
    public bool IsGrpc { get; init; }

    /// <summary>Turns what the servers speak into HTTP/1.1, or null if they do that themselves. Always the same object for one protocol.</summary>
    public Func<Transport, BufferPool, Translator>? Wrap => App?.Wrap ?? (IsHttp2 ? Http2Client.Wrap : null);

    /// <summary>How responses are stored, or null if they are not.</summary>
    public CacheSettings? Cache { get; init; }

    public required CacheSet Caches { get; init; }

    /// <summary>The servers for <see cref="Target"/>.</summary>
    public GroupUse? Servers { get; init; }

    /// <summary>The address, if it has variables.</summary>
    public ValueTemplate? DynamicTarget { get; init; }

    public required UpstreamSet Upstreams { get; init; }

    /// <summary>Looks up names that come from variables.</summary>
    public required INameResolver Resolver { get; init; }

    /// <summary>The length of the location's path, which the path of <see cref="Target"/> replaces.</summary>
    public int LocationLength { get; init; }

    public byte[]? Method { get; init; }

    public required SentHeader[] Headers { get; init; }

    public ValueTemplate? Host { get; init; }

    public ValueTemplate? Upgrade { get; init; }

    public ValueTemplate? Connection { get; init; }

    public ValueTemplate? Body { get; init; }

    public bool PassHeaders { get; init; }

    public bool PassBody { get; init; }

    /// <summary>Whether header names with an underscore are passed on.</summary>
    public bool AllowUnderscores { get; init; }

    public required byte[][] HiddenHeaders { get; init; }

    public required byte[][] PassedHeaders { get; init; }

    public AccelHeaders Accel { get; init; }

    /// <summary>Whether a variable shows response headers, so that they must be kept.</summary>
    public bool SavesHeaders { get; init; }

    /// <summary>The same for the lines after the body.</summary>
    public bool SavesTrailers { get; init; }

    public bool InterceptErrors { get; init; }

    public required RedirectRule[] Redirects { get; init; }

    /// <summary>Where large request bodies are saved first, or null to pass them on as they come.</summary>
    public string? BodyFolder { get; init; }

    /// <summary>Where a body goes whose length the client did not tell, for protocols that must know it first.</summary>
    public string? UnknownLengthFolder { get; init; }

    /// <summary>Whether the other server finishes its work even if the client is gone.</summary>
    public bool IgnoresClientAbort { get; init; }

    /// <summary>How many 16 KB buffers a response may fill ahead of the client. One means none.</summary>
    public int ReadAheadBuffers { get; init; }

    public int MaxHeadBytes { get; init; }

    public long ConnectTimeoutMs { get; init; }

    public long SendTimeoutMs { get; init; }

    public long ReadTimeoutMs { get; init; }

    public NextUpstream Next { get; init; }

    /// <summary>The most servers to try, or zero for all of them.</summary>
    public int MaxTries { get; init; }

    /// <summary>After this time no other server is tried. Zero means no limit.</summary>
    public long TriesTimeoutMs { get; init; }

    public TlsClient? Tls { get; init; }

    /// <summary>The name that the certificate must be for. Null means the host in the address.</summary>
    public ValueTemplate? TlsName { get; init; }

    public bool SetsHeader(ReadOnlySpan<byte> name)
    {
        foreach (SentHeader header in Headers)
        {
            if (header.Name.Length == name.Length && Ascii.EqualsIgnoreCase(header.Name, name))
            {
                return true;
            }
        }

        return false;
    }

    public bool Hides(ReadOnlySpan<byte> name)
    {
        if (Contains(HiddenHeaders, name))
        {
            return true;
        }

        // Our own server writes the first two. The others talk to a proxy and not to clients.
        bool byDefault = Ascii.EqualsIgnoreCase(name, "date"u8) || Ascii.EqualsIgnoreCase(name, "server"u8) || Ascii.EqualsIgnoreCase(name, "x-pad"u8)
            || HeaderRules.StartsWith(name, "x-accel-"u8);
        return byDefault && !Contains(PassedHeaders, name);
    }

    private static bool Contains(byte[][] names, ReadOnlySpan<byte> name)
    {
        foreach (byte[] candidate in names)
        {
            if (Ascii.EqualsIgnoreCase(candidate, name))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>Which headers may cross the proxy.</summary>
internal static class HeaderRules
{
    /// <summary>Whether a header is about one connection only, so that it must never be passed on (RFC 9110, 7.6.1).</summary>
    public static bool IsHopByHop(ReadOnlySpan<byte> name, KnownHeader known)
    {
        if (known is KnownHeader.Connection or KnownHeader.TransferEncoding or KnownHeader.Upgrade)
        {
            return true;
        }

        return name.Length switch
        {
            2 => Ascii.EqualsIgnoreCase(name, "te"u8),
            7 => Ascii.EqualsIgnoreCase(name, "trailer"u8),
            10 => Ascii.EqualsIgnoreCase(name, "keep-alive"u8),
            14 => Ascii.EqualsIgnoreCase(name, "http2-settings"u8),
            16 => Ascii.EqualsIgnoreCase(name, "proxy-connection"u8),
            18 => Ascii.EqualsIgnoreCase(name, "proxy-authenticate"u8),
            19 => Ascii.EqualsIgnoreCase(name, "proxy-authorization"u8),
            _ => false,
        };
    }

    /// <summary>Whether a header claims something about the client that only a proxy can know.</summary>
    public static bool IsForwarding(ReadOnlySpan<byte> name) =>
        StartsWith(name, "x-forwarded-"u8) || Ascii.EqualsIgnoreCase(name, "x-real-ip"u8) || Ascii.EqualsIgnoreCase(name, "forwarded"u8);

    /// <summary>
    /// Whether every program reads the name in the same way. Many turn both "-" and "_" into the
    /// same variable name, so <c>X_Real_IP</c> could stand in for a header that the proxy sets.
    /// </summary>
    public static bool IsPlainName(ReadOnlySpan<byte> name, bool allowUnderscores)
    {
        foreach (byte b in name)
        {
            if (!char.IsAsciiLetterOrDigit((char)b) && b != '-' && !(allowUnderscores && b == '_'))
            {
                return false;
            }
        }

        return true;
    }

    public static bool StartsWith(ReadOnlySpan<byte> name, ReadOnlySpan<byte> prefix) =>
        name.Length >= prefix.Length && Ascii.EqualsIgnoreCase(name[..prefix.Length], prefix);
}
