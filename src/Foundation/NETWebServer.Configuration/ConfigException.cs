namespace NETWebServer.Configuration;

/// <summary>A place in a configuration file. Lines and columns start at 1.</summary>
public readonly record struct ConfigLocation(string File, int Line, int Column)
{
    public override string ToString() => $"{File}:{Line}:{Column}";
}

/// <summary>A problem found while reading configuration.</summary>
public readonly record struct ConfigProblem(ConfigLocation Location, string Message)
{
    public override string ToString() => $"{Message} in {Location}";
}

/// <summary>A problem that makes the configuration unusable.</summary>
public sealed class ConfigException(ConfigProblem problem) : Exception(problem.ToString())
{
    public ConfigException(ConfigLocation location, string message)
        : this(new ConfigProblem(location, message))
    {
    }

    public ConfigProblem Problem { get; } = problem;
}
