using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using NETWebServer.Core;

namespace NETWebServer.Logging;

/// <summary>Where and how entries go to a syslog server, as nginx writes it: <c>syslog:server=192.0.2.1,tag=web</c>.</summary>
public sealed record SyslogAddress
{
    public const string Prefix = "syslog:";

    private const int DefaultPort = 514;

    private static readonly string[] Facilities =
    [
        "kern", "user", "mail", "daemon", "auth", "intern", "lpr", "news", "uucp", "clock", "authpriv", "ftp", "ntp", "audit", "alert", "cron",
        "local0", "local1", "local2", "local3", "local4", "local5", "local6", "local7",
    ];

    /// <summary>As written. Equal texts mean the same log.</summary>
    public string Text { get; private init; } = "";

    /// <summary>The path of a local socket, or null.</summary>
    public string? Path { get; private init; }

    public string Host { get; private init; } = "";

    public int Port { get; private init; } = DefaultPort;

    public int Facility { get; private init; } = Array.IndexOf(Facilities, "local7");

    /// <summary>For access logs. Entries of the error log have their own.</summary>
    public LogLevel Severity { get; private init; } = LogLevel.Info;

    public string Tag { get; private init; } = "netwebserver";

    public bool HasHostName { get; private init; } = true;

    public static bool IsOne(string text) => text is not null && text.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>Reads the text. Returns null with a reason if something is wrong.</summary>
    public static SyslogAddress? Parse(string text, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(text);
        var result = new SyslogAddress { Text = text };
        problem = null;
        foreach (string part in text[Prefix.Length..].Split(','))
        {
            int equals = part.IndexOf('=', StringComparison.Ordinal);
            string value = part[(equals + 1)..];
            switch (equals < 0 ? part : part[..equals])
            {
                case "server" when value.StartsWith("unix:", StringComparison.Ordinal) && value.Length > 5:
                    if (OperatingSystem.IsWindows())
                    {
                        problem = "Windows has no local sockets for syslog; use an address";
                        return null;
                    }

                    result = result with { Path = value[5..] };
                    break;
                case "server" when TrySplit(value, out string host, out int port):
                    result = result with { Host = host, Port = port };
                    break;
                case "facility" when Array.IndexOf(Facilities, value) is >= 0 and int facility:
                    result = result with { Facility = facility };
                    break;
                case "severity" when LogLevels.TryParse(value, out LogLevel severity):
                    result = result with { Severity = severity };
                    break;
                case "tag" when value.Length is > 0 and <= 32 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'):
                    result = result with { Tag = value };
                    break;
                case "nohostname" when equals < 0:
                    result = result with { HasHostName = false };
                    break;
                default:
                    problem = $"invalid syslog parameter \"{part}\"";
                    return null;
            }
        }

        if (result.Path is null && result.Host.Length == 0)
        {
            problem = "\"syslog:\" needs \"server=\"";
            return null;
        }

        return result;
    }

    private static bool TrySplit(string text, out string host, out int port)
    {
        (host, port) = (text, DefaultPort);
        int colon = text.LastIndexOf(':');
        if (colon >= 0 && !text.EndsWith(']'))
        {
            host = text[..colon];
            if (!int.TryParse(text.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)
            {
                return false;
            }
        }

        if (host.StartsWith('[') && host.EndsWith(']'))
        {
            host = host[1..^1];
            return IPAddress.TryParse(host, out _);
        }

        return host.Length > 0 && Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4;
    }
}

/// <summary>
/// Sends each entry as one datagram in the form of RFC 3164, as nginx does. What cannot be sent
/// stays in the buffers of the channel and is tried again. A datagram that gets lost on the way is not noticed.
/// </summary>
public sealed class SyslogLogOutput : LogOutput
{
    /// <summary>The longest message. Longer ones are cut, because many servers refuse them.</summary>
    public const int MaxMessageBytes = 8 * 1024;

    private const int MaxWaitMs = 100;

    private readonly SyslogAddress _address;
    private readonly EndPoint _server;
    private readonly TimeProvider _time;
    private readonly byte[] _tag;
    private readonly byte[] _buffer = new byte[MaxMessageBytes];
    private readonly bool _isErrorLog;
    private Socket? _socket;

    /// <param name="address">Where to send.</param>
    /// <param name="isErrorLog">Whether the entries come from <see cref="ErrorLog"/> and contain their level.</param>
    /// <param name="time">The clock.</param>
    /// <exception cref="IOException">The name of the server is not known.</exception>
    public SyslogLogOutput(SyslogAddress address, bool isErrorLog, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(address);
        _address = address;
        _isErrorLog = isErrorLog;
        _time = time ?? TimeProvider.System;
        _server = address.Path is { } path ? new UnixDomainSocketEndPoint(path) : new IPEndPoint(Find(address.Host), address.Port);

        // The name must stay one word, or a reader would take the rest for something else.
        string host = new([.. Environment.MachineName.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_')]);
        _tag = Encoding.ASCII.GetBytes(address.HasHostName && host.Length > 0 ? $"{host} {address.Tag}: " : $"{address.Tag}: ");
    }

    public override string Name => _address.Text;

    public override void Write(ReadOnlySpan<byte> bytes)
    {
        Written = 0;
        while (Written < bytes.Length)
        {
            ReadOnlySpan<byte> rest = bytes[Written..];
            int end = rest.IndexOf((byte)'\n');
            int length = end < 0 ? rest.Length : end;
            if (length > 0)
            {
                Send(rest[..length]);
            }

            Written += end < 0 ? length : end + 1;
        }
    }

    /// <summary>A local syslog service that was restarted has a new socket.</summary>
    public override void Reopen() => Close();

    protected override void Dispose(bool disposing) => Close();

    private static IPAddress Find(string host)
    {
        try
        {
            return IPAddress.TryParse(host, out IPAddress? address) ? address : Dns.GetHostAddresses(host)[0];
        }
        catch (Exception e) when (e is SocketException or IndexOutOfRangeException)
        {
            throw new IOException($"cannot find the syslog server \"{host}\": {e.Message}", e);
        }
    }

    private void Send(ReadOnlySpan<byte> entry)
    {
        // The rest of the buffer cuts off what is too long.
        var writer = new ByteWriter(_buffer);
        writer.Append((byte)'<');
        writer.Append((_address.Facility * 8) + (int)(_isErrorLog ? LevelOf(entry) : _address.Severity) - 1);
        writer.Append((byte)'>');
        DateTimeOffset now = _time.GetLocalNow();
        writer.AppendFormatted(now, "MMM ");
        writer.Append(now.Day < 10 ? " "u8 : default);
        writer.Append(now.Day);
        writer.AppendFormatted(now, " HH:mm:ss ");
        writer.Append(_tag);
        writer.Append(entry[..Math.Min(entry.Length, _buffer.Length - writer.Length)]);
        try
        {
            Send(Open(), _buffer.AsSpan(0, writer.Length));
        }
        catch (SocketException e)
        {
            Close();
            throw new IOException($"cannot send to the syslog server: {e.Message}", e);
        }
    }

    private static void Send(Socket socket, ReadOnlySpan<byte> message)
    {
        while (true)
        {
            socket.Send(message, SocketFlags.None, out SocketError error);
            if (error == SocketError.Success)
            {
                return;
            }

            // All logs share one thread, so a server that takes nothing must not hold it for long.
            if (error is not (SocketError.WouldBlock or SocketError.NoBufferSpaceAvailable) || !socket.Poll(TimeSpan.FromMilliseconds(MaxWaitMs), SelectMode.SelectWrite))
            {
                throw new SocketException((int)error);
            }
        }
    }

    private Socket Open()
    {
        if (_socket is null)
        {
            var socket = new Socket(_server.AddressFamily, SocketType.Dgram, _address.Path is null ? ProtocolType.Udp : ProtocolType.Unspecified);
            try
            {
                socket.Connect(_server);
                socket.Blocking = false;
                _socket = socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        return _socket;
    }

    private void Close()
    {
        _socket?.Dispose();
        _socket = null;
    }

    /// <summary>The level stands in the first brackets, after the time.</summary>
    private static LogLevel LevelOf(ReadOnlySpan<byte> entry)
    {
        int start = entry.IndexOf((byte)'[') + 1;
        int length = entry[start..].IndexOf((byte)']');
        return start is > 0 and < 30 && length is > 0 and < 10 && LogLevels.TryParse(Encoding.ASCII.GetString(entry.Slice(start, length)), out LogLevel level)
            ? level
            : LogLevel.Error;
    }
}
