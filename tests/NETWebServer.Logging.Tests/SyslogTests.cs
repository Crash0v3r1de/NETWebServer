using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NETWebServer.Logging.Tests;

public sealed class SyslogTests : IDisposable
{
    private readonly Socket _server = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveTimeout = 5000 };

    public SyslogTests() => _server.Bind(new IPEndPoint(IPAddress.Loopback, 0));

    public void Dispose() => _server.Dispose();

    private string Address(string more = "") => $"syslog:server={_server.LocalEndPoint}{more}";

    private static SyslogAddress Parse(string text)
    {
        SyslogAddress? address = SyslogAddress.Parse(text, out string? problem);
        Assert.Null(problem);
        return address!;
    }

    private static string Receive(Socket server)
    {
        byte[] buffer = new byte[64 * 1024];
        return Encoding.UTF8.GetString(buffer, 0, server.Receive(buffer));
    }

    [Theory]
    [InlineData("syslog:server=10.0.0.1", "10.0.0.1", 514)]
    [InlineData("syslog:server=logs.example.com:1514,tag=a_b", "logs.example.com", 1514)]
    [InlineData("syslog:facility=mail,server=[2001:db8::1]:5,nohostname,severity=debug", "2001:db8::1", 5)]
    [InlineData("syslog:server=[::1]", "::1", 514)]
    public void Reads_addresses(string text, string host, int port)
    {
        SyslogAddress address = Parse(text);
        Assert.Equal((host, port), (address.Host, address.Port));
    }

    [Theory]
    [InlineData("syslog:")]
    [InlineData("syslog:tag=a")]
    [InlineData("syslog:server=")]
    [InlineData("syslog:server=a:0")]
    [InlineData("syslog:server=a:65536")]
    [InlineData("syslog:server=::1")]
    [InlineData("syslog:server=[a]")]
    [InlineData("syslog:server=a b")]
    [InlineData("syslog:server=a,tag=a b")]
    [InlineData("syslog:server=a,tag=")]
    [InlineData("syslog:server=a,facility=x")]
    [InlineData("syslog:server=a,severity=x")]
    [InlineData("syslog:server=a,nohostname=1")]
    [InlineData("syslog:server=a,")]
    public void Refuses_wrong_addresses(string text)
    {
        Assert.Null(SyslogAddress.Parse(text, out string? problem));
        Assert.NotNull(problem);
    }

    [Fact]
    public void Sends_one_message_for_each_entry()
    {
        using var output = new SyslogLogOutput(Parse(Address(",facility=local0,tag=shop")), isErrorLog: false, new FixedTime());
        output.Write("first\nsecond <1>\n\nthird"u8);
        Assert.Matches("^<134>Feb  3 04:05:06 [A-Za-z0-9._-]+ shop: first$", Receive(_server));
        Assert.EndsWith(" shop: second <1>", Receive(_server), StringComparison.Ordinal);
        Assert.EndsWith(" shop: third", Receive(_server), StringComparison.Ordinal);
        output.Write([.. Enumerable.Repeat((byte)'x', 20_000), (byte)'\n', (byte)'y']);
        Assert.Equal(SyslogLogOutput.MaxMessageBytes, Receive(_server).Length);
        Assert.EndsWith(": y", Receive(_server), StringComparison.Ordinal);
    }

    [Fact]
    public void Each_error_keeps_its_level_and_each_log_has_its_own_limit()
    {
        using var second = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveTimeout = 5000 };
        second.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var pump = new LogPump();
        LogChannel Open(string address) => pump.Open(new SyslogLogOutput(Parse(address + ",nohostname"), isErrorLog: true), LogOverflow.Drop, immediate: true);
        var log = new ErrorLog(null, LogLevel.Error);
        log.Redirect([(Open(Address()), LogLevel.Info), (Open($"syslog:server={second.LocalEndPoint}"), LogLevel.Error)]);
        Assert.True(log.IsEnabled(LogLevel.Info));
        log.Write(LogLevel.Info, LogEvent.None, "a [crit] b");
        log.Write(LogLevel.Critical, LogEvent.None, "c\nd");
        Assert.Matches(@"^<190>\w{3} [ \d]\d [\d:]{8} netwebserver: [\d/]+ [\d:]+ \[info\] \d+: a \[crit\] b$", Receive(_server));
        Assert.StartsWith("<186>", Receive(_server), StringComparison.Ordinal);
        Assert.EndsWith("c\\u000Ad", Receive(second), StringComparison.Ordinal);
    }

    [Fact]
    public void A_local_service_may_start_later_and_again()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no local datagram sockets.");
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            using var output = new SyslogLogOutput(Parse($"syslog:server=unix:{path}"), isErrorLog: false);
            Assert.Throws<IOException>(() => output.Write("a\nb\n"u8));
            Assert.Equal(0, output.Written);
            for (int i = 0; i < 2; i++)
            {
                using var server = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified) { ReceiveTimeout = 5000 };
                server.Bind(new UnixDomainSocketEndPoint(path));
                try
                {
                    output.Write("a\nb\n"u8);
                }
                catch (IOException)
                {
                    // The old socket is gone. The next attempt finds the new one.
                    Assert.Equal((1, 0), (i, output.Written));
                    output.Write("a\nb\n"u8);
                }

                Assert.EndsWith(": a", Receive(server), StringComparison.Ordinal);
                Assert.EndsWith(": b", Receive(server), StringComparison.Ordinal);

                // A service that takes nothing must not stop the thread of all logs.
                Assert.Throws<IOException>(() => output.Write(Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("x\n", 100_000)))));
                File.Delete(path);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class FixedTime : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => new(2026, 2, 3, 4, 5, 6, TimeSpan.Zero);
    }
}
