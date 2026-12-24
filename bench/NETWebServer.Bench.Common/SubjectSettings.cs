using System.Net;
using NETWebServer.Configuration;

namespace NETWebServer.Bench.Common;

public enum SubjectForm
{
    /// <summary>The smallest possible handler, to compare engines alone.</summary>
    Bare,

    /// <summary>Behind the NETWebServer request pipeline.</summary>
    Integrated,
}

/// <summary>What <c>subject.conf</c> says. Every subject applies the same limits.</summary>
public sealed class SubjectSettings : IConfigSettings
{
    private static readonly string[] InMain = [ConfigBinder.Main];

    private static readonly DirectiveSpec[] Directives =
    [
        new("listen", InMain, 1, 1, c =>
        {
            if (IPEndPoint.TryParse(c.Arg(0), out IPEndPoint? address) && address.Port != 0)
            {
                Of(c).Listen = address;
            }
            else
            {
                c.Error(0, $"\"listen\" needs an address and port, not \"{c.Arg(0)}\"");
            }
        }),
        new("form", InMain, 1, 1, c =>
        {
            switch (c.Arg(0))
            {
                case "bare":
                    Of(c).Form = SubjectForm.Bare;
                    break;
                case "integrated":
                    Of(c).Form = SubjectForm.Integrated;
                    break;
                default:
                    c.Error(0, "\"form\" must be \"bare\" or \"integrated\"");
                    break;
            }
        }),
        new("processors", InMain, 1, 1, c => Of(c).Processors = (int)c.Number(0, 0, 64)),
        new("request_header_max", InMain, 1, 1, c => Of(c).RequestHeaderMax = (int)c.Size(0, 1024, 1 << 24)),
        new("header_count_max", InMain, 1, 1, c => Of(c).HeaderCountMax = (int)c.Number(0, 1, 10_000)),
        new("header_timeout", InMain, 1, 1, c => Of(c).HeaderTimeout = c.Time(0)),
        new("keepalive_timeout", InMain, 1, 1, c => Of(c).KeepAliveTimeout = c.Time(0)),
        new("body_max", InMain, 1, 1, c => Of(c).BodyMax = c.Size(0, 1)),
        new("connections_max", InMain, 1, 1, c => Of(c).ConnectionsMax = (int)c.Number(0, 1, 10_000_000)),
        new("backlog", InMain, 1, 1, c => Of(c).Backlog = (int)c.Number(0, 1, 65_535)),
    ];

    public IPEndPoint Listen { get; set; } = new(IPAddress.Loopback, 18080);

    public SubjectForm Form { get; set; }

    /// <summary>How many logical processors to use, or 0 for all.</summary>
    public int Processors { get; set; }

    public int RequestHeaderMax { get; set; } = 32 << 10;

    public int HeaderCountMax { get; set; } = 100;

    public TimeSpan HeaderTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public TimeSpan KeepAliveTimeout { get; set; } = TimeSpan.FromSeconds(75);

    public long BodyMax { get; set; } = 64 << 20;

    public int ConnectionsMax { get; set; } = 100_000;

    public int Backlog { get; set; } = 4096;

    /// <exception cref="ConfigException">The file cannot be used.</exception>
    public static SubjectSettings Load(string path)
    {
        ConfigResult result = new ConfigBinder(Directives).Bind(ConfigDocument.Load(path));
        return result.Ok ? result.Root.Get<SubjectSettings>() : throw new ConfigException(result.Errors[0]);
    }

    /// <summary>Writes the file that <see cref="Load"/> reads.</summary>
    public string ToConfig() =>
        $"""
        listen {Listen};
        form {(Form == SubjectForm.Bare ? "bare" : "integrated")};
        processors {Processors};

        request_header_max {RequestHeaderMax};
        header_count_max {HeaderCountMax};
        header_timeout {HeaderTimeout.TotalMilliseconds:F0}ms;
        keepalive_timeout {KeepAliveTimeout.TotalMilliseconds:F0}ms;
        body_max {BodyMax};
        connections_max {ConnectionsMax};
        backlog {Backlog};

        """;

    public void InheritFrom(IConfigSettings? outer)
    {
        // subject.conf has no blocks, so there is nothing to inherit.
    }

    private static SubjectSettings Of(DirectiveContext c) => c.Scope.Get<SubjectSettings>();
}
