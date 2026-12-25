using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Security.Authentication;
using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Core;
using NETWebServer.Http;

namespace NETWebServer.StreamProxy;

/// <summary>Writes a variable's value. Returns false if it has none for this session.</summary>
internal delegate bool StreamGetter(StreamSession session, ref ByteWriter writer);

/// <summary>The variables of a <c>stream</c> block: those that are built in, and those from <c>map</c>.</summary>
internal sealed class StreamVariables : IConfigSettings
{
    private static readonly FrozenDictionary<string, StreamGetter> Known = new Dictionary<string, StreamGetter>
    {
        ["remote_addr"] = static (s, ref w) =>
        {
            s.Client.AppendAddress(ref w);
            return true;
        },
        ["remote_port"] = static (s, ref w) => Number(s.Client.Port, ref w),
        ["binary_remote_addr"] = static (s, ref w) =>
        {
            // For IPv6 only the /64 network, because one client controls all addresses in it.
            Span<byte> address = stackalloc byte[16];
            BinaryPrimitives.WriteUInt128BigEndian(address, s.Client.LimitKey);
            w.Append(s.Client.IsIPv4 ? address[12..] : address[..8]);
            return true;
        },
        ["realip_remote_addr"] = static (s, ref w) =>
        {
            s.Peer.AppendAddress(ref w);
            return true;
        },
        ["realip_remote_port"] = static (s, ref w) => Number(s.Peer.Port, ref w),
        ["server_addr"] = static (s, ref w) =>
        {
            s.Local.AppendAddress(ref w);
            return true;
        },
        ["server_port"] = static (s, ref w) => Number(s.Local.Port, ref w),
        ["protocol"] = static (_, ref w) => Bytes("TCP"u8, ref w),
        ["connection"] = static (s, ref w) => Number(s.Id, ref w),
        ["status"] = static (s, ref w) => Number(s.Status, ref w),
        ["bytes_received"] = static (s, ref w) => Number(s.Received, ref w),
        ["bytes_sent"] = static (s, ref w) => Number(s.Sent, ref w),
        ["session_time"] = static (s, ref w) => Seconds(s.ElapsedMs, ref w),
        ["upstream_addr"] = static (s, ref w) =>
        {
            for (int i = 0; i < s.Tried.Count; i++)
            {
                w.Append(i == 0 ? default : ", "u8);
                w.Append(s.Tried[i].Name.Span);
            }

            return s.Tried.Count > 0;
        },
        ["upstream_connect_time"] = static (s, ref w) => Seconds(s.ConnectMs, ref w),
        ["upstream_first_byte_time"] = static (s, ref w) => Seconds(s.FirstByteMs, ref w),
        ["upstream_session_time"] = static (s, ref w) => Seconds(s.ServerMs, ref w),
        ["upstream_bytes_sent"] = static (s, ref w) => Number(s.ServerSent, ref w),
        ["upstream_bytes_received"] = static (s, ref w) => Number(s.ServerReceived, ref w),
        ["ssl_protocol"] = static (s, ref w) => s.Tls is { Protocol: not SslProtocols.None } tls && Bytes(tls.Protocol == SslProtocols.Tls13 ? "TLSv1.3"u8 : "TLSv1.2"u8, ref w),
        ["ssl_cipher"] = static (s, ref w) => s.Tls is { Protocol: not SslProtocols.None } tls && Text(tls.CipherSuite.ToString(), ref w),
        ["ssl_server_name"] = static (s, ref w) => s.Tls?.ServerName is { } name && Text(name, ref w),
        ["ssl_alpn_protocol"] = static (s, ref w) => s.Tls is { } tls && Bytes(tls.ApplicationProtocol.Span, ref w),
        ["ssl_client_verify"] = static (s, ref w) => s.Tls is { } tls
            && Text(tls.ClientCertificate is null ? "NONE" : tls.ClientProblem is { } problem ? $"FAILED:{problem}" : "SUCCESS", ref w),
        ["ssl_client_s_dn"] = static (s, ref w) => s.Tls?.ClientCertificate is { } c && Text(c.Subject, ref w),
        ["ssl_client_i_dn"] = static (s, ref w) => s.Tls?.ClientCertificate is { } c && Text(c.Issuer, ref w),
        ["ssl_client_serial"] = static (s, ref w) => s.Tls?.ClientCertificate is { } c && Text(c.SerialNumber, ref w),
        ["ssl_client_fingerprint"] = static (s, ref w) => s.Tls?.ClientCertificate is { } c && Text(c.Thumbprint.ToLowerInvariant(), ref w),
        ["ssl_preread_server_name"] = static (s, ref w) => Bytes(s.PrereadName, ref w),
        ["ssl_preread_alpn_protocols"] = static (s, ref w) => Bytes(s.PrereadProtocols, ref w),
        ["ssl_preread_protocol"] = static (s, ref w) => Bytes(
            s.PrereadVersion switch { 0x0304 => "TLSv1.3"u8, 0x0303 => "TLSv1.2"u8, 0x0302 => "TLSv1.1"u8, 0x0301 => "TLSv1"u8, 0x0300 => "SSLv3"u8, _ => default }, ref w),
        ["pid"] = Shared("pid"),
        ["msec"] = Shared("msec"),
        ["time_iso8601"] = Shared("time_iso8601"),
        ["time_local"] = Shared("time_local"),
        ["hostname"] = Shared("hostname"),
    }.ToFrozenDictionary();

    // What the client alone decides about.
    private static readonly HashSet<string> FromClient = ["ssl_server_name", "ssl_preread_server_name", "ssl_preread_alpn_protocols", "ssl_alpn_protocol"];

    private readonly Dictionary<string, StreamMap> _maps = [];
    private readonly List<(string Name, ConfigLocation Location)> _references = [];

    public static StreamVariables Of(ConfigScope scope)
    {
        while (scope.Context != "stream" && scope.Outer is not null)
        {
            scope = scope.Outer;
        }

        return scope.Get<StreamVariables>();
    }

    public void InheritFrom(IConfigSettings? outer)
    {
    }

    /// <summary>Whether a variable has whatever the client sends.</summary>
    public static bool IsFromClient(string name) => FromClient.Contains(name);

    /// <summary>Returns false if the name is taken.</summary>
    public bool TryAdd(string name, StreamMap map) => !Known.ContainsKey(name) && _maps.TryAdd(name, map);

    /// <summary>Finds a variable. One from a <c>map</c> may be defined further down.</summary>
    public StreamGetter Reference(string name, ConfigLocation location)
    {
        if (Known.TryGetValue(name, out StreamGetter? getter))
        {
            return getter;
        }

        _references.Add((name, location));
        return (session, ref writer) => _maps[name].Write(session, ref writer);
    }

    public void Check(List<ConfigProblem> errors)
    {
        foreach ((string name, ConfigLocation location) in _references.Where(r => !_maps.ContainsKey(r.Name)))
        {
            errors.Add(new ConfigProblem(location, $"unknown variable \"${name}\" in a \"stream\" block"));
        }

        foreach ((string name, StreamMap map) in _maps)
        {
            if (Needs(map, name, []))
            {
                errors.Add(new ConfigProblem(map.Location, $"the value of \"${name}\" depends on itself"));
            }
        }
    }

    private bool Needs(StreamMap map, string name, HashSet<string> seen) =>
        map.Sources.Any(s => s == name || (seen.Add(s) && _maps.TryGetValue(s, out StreamMap? next) && Needs(next, name, seen)));

    /// <summary>Those that have nothing to do with a request.</summary>
    private static StreamGetter Shared(string name)
    {
        VariableGetter getter = Variables.Find(name)!;
        return (_, ref writer) => getter(null!, ref writer);
    }

    private static bool Text(string value, ref ByteWriter writer)
    {
        writer.Append(value);
        return true;
    }

    private static bool Bytes(scoped ReadOnlySpan<byte> value, ref ByteWriter writer)
    {
        writer.Append(value);
        return !value.IsEmpty;
    }

    private static bool Number(long value, ref ByteWriter writer)
    {
        writer.Append(value);
        return true;
    }

    /// <summary>A time, unless it is negative, which means that it never began.</summary>
    private static bool Seconds(long milliseconds, ref ByteWriter writer)
    {
        if (milliseconds < 0)
        {
            return false;
        }

        writer.AppendSeconds(milliseconds);
        return true;
    }
}

/// <summary><c>map source $variable { value result; }</c></summary>
internal sealed class StreamMap
{
    private const int MaxSourceBytes = 1024;

    private readonly StreamTemplate _source;
    private readonly Dictionary<string, StreamTemplate> _exact = new(StringComparer.OrdinalIgnoreCase);
    private readonly HostNames<StreamTemplate> _hosts = new();
    private readonly List<StreamTemplate> _results = [];
    private StreamTemplate? _fallback;

    private StreamMap(StreamTemplate source, ConfigLocation location)
    {
        _source = source;
        Location = location;
    }

    public ConfigLocation Location { get; }

    /// <summary>The variables that decide about the value.</summary>
    public IEnumerable<string> Sources => _source.Names.Concat(_results.SelectMany(r => r.Names));

    public static void Apply(DirectiveContext c)
    {
        StreamTemplate? source = StreamTemplate.Compile(c, 0);
        string? name = HttpVariables.NameIn(c, 1);
        if (source is null || name is null)
        {
            return;
        }

        var map = new StreamMap(source, c.Directive.Location);
        bool useHosts = c.Entries.Any(e => e.Name == "hostnames");
        foreach (ConfigDirective entry in c.Entries.Where(e => e is not { Args.Count: 0, Name: "hostnames" or "volatile" }))
        {
            if (entry.Args.Count != 1 || entry.Block is not null)
            {
                c.Error(entry, "a line in \"map\" needs one value and one result");
                continue;
            }

            StreamTemplate? result = StreamTemplate.Compile(entry.Arg(0), StreamVariables.Of(c.Scope), entry.Location, out string? error);
            if (result is null)
            {
                c.Error(entry, error!);
            }
            else if (!map.TryAdd(entry.Name, result, useHosts, out error))
            {
                c.Error(entry, error!);
            }
        }

        if (!StreamVariables.Of(c.Scope).TryAdd(name, map))
        {
            c.Error(1, $"variable \"${name}\" already exists");
        }
    }

    public bool Write(StreamSession session, ref ByteWriter writer)
    {
        Span<byte> bytes = stackalloc byte[MaxSourceBytes];
        var value = new ByteWriter(bytes);
        _source.Write(session, ref value);

        // A value that is too long is none of those in the list.
        StreamTemplate? result = value.Truncated ? _fallback : Find(value.Written);
        int before = writer.Length;
        result?.Write(session, ref writer);
        return writer.Length > before;
    }

    private bool TryAdd(string key, StreamTemplate result, bool useHosts, out string? problem)
    {
        problem = null;
        bool added;
        if (key == "default")
        {
            added = _fallback is null;
            _fallback = result;
        }
        else if (key.StartsWith('~'))
        {
            problem = "regular expressions cannot be used in the \"map\" of a \"stream\" block";
            return false;
        }
        else if (useHosts && HostName.Parse(key, out _) is { Kind: not HostNameKind.Exact } host)
        {
            added = _hosts.Add(host, result);
        }
        else
        {
            // A backslash allows the special words themselves, as in nginx.
            added = _exact.TryAdd(key.StartsWith('\\') ? key[1..] : key, result);
        }

        _results.Add(result);
        problem = added ? null : $"\"{key}\" is there twice";
        return added;
    }

    private StreamTemplate? Find(ReadOnlySpan<byte> value)
    {
        Span<char> text = stackalloc char[MaxSourceBytes];
        return Encoding.UTF8.TryGetChars(value, text, out int length)
            && _exact.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(text[..length], out StreamTemplate? result)
            ? result
            : _hosts.Find(value, null) ?? _fallback;
    }
}
