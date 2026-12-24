using System.Text.Json.Serialization;
using NETWebServer.Bench.Common;

namespace NETWebServer.Bench.Runner.Remote;

/// <summary>Everything the load machine can ask for. There is no way to name a program, a path or an option.</summary>
internal enum ControlCommand
{
    /// <summary>First message: checks that both machines have the same package.</summary>
    Hello,
    Start,
    Counters,
    Collect,
    Stop,

    /// <summary>Tests whether the server machine rewrites HTTP.</summary>
    Filter,

    /// <summary>Opens the test port for a few seconds to measure the network.</summary>
    Speed,
}

internal sealed record ControlRequest(ControlCommand Command)
{
    /// <summary>Must be one of the names the server side knows.</summary>
    public string Subject { get; init; } = "";

    public string Form { get; init; } = "";

    /// <summary>Must be in the server's own copy of the definition.</summary>
    public string Scenario { get; init; } = "";

    public int Processors { get; init; }

    public string Version { get; init; } = "";

    public string DefinitionHash { get; init; } = "";

    public bool Quick { get; init; }
}

internal enum ControlStatus
{
    Ok,

    /// <summary>The subject does not have this form.</summary>
    Unavailable,

    /// <summary>The subject crashed or did not answer.</summary>
    SubjectFailed,

    /// <summary>The request was not acceptable.</summary>
    Refused,
}

internal sealed record ControlReply(ControlStatus Status)
{
    public string Text { get; init; } = "";

    public string Os { get; init; } = "";

    public IReadOnlyList<string> Available { get; init; } = [];

    public bool HttpFiltered { get; init; }

    public int Port { get; init; }

    public double StartupMs { get; init; }

    public long ProgramBytes { get; init; }

    public Counters? Counters { get; init; }
}

[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
[JsonSerializable(typeof(ControlRequest))]
[JsonSerializable(typeof(ControlReply))]
internal sealed partial class ControlJson : JsonSerializerContext;
