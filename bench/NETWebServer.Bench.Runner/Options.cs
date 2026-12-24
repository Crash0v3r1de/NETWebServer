using System.Net;

namespace NETWebServer.Bench.Runner;

internal enum RunnerCommand
{
    /// <summary>Everything on this machine, for development.</summary>
    Local,

    /// <summary>Machine A: runs the engines.</summary>
    Server,

    /// <summary>Machine B: makes the load and keeps the results.</summary>
    Load,

    /// <summary>Creates a report again, or one report over several runs.</summary>
    Report,
}

/// <summary>The command line.</summary>
internal sealed record Options(RunnerCommand Command)
{
    public const int DefaultControlPort = 18079;

    public const string Usage =
        """
        usage:
          nws-bench local  [--quick] [--check | --estimate | --security] [--subjects a,b]
          nws-bench server --listen ADDRESS [--client ADDRESS]
          nws-bench load   --server ADDRESS --code CODE [--quick] [--check | --estimate | --security] [--subjects a,b]
          nws-bench report FOLDER... [--output FOLDER] [--round N]
        options:
          --root FOLDER       the test package (default: the folder above the program)
          --results FOLDER    where results go (default: bench/results in the package)
          --definition FILE   another test definition; both machines need the same one
          --port PORT         control port (default 18079); the engines always use 18080
          --nginx PROGRAM     nginx program for the reference results (local and server)
          --ignore-noise      go on although the machine is too noisy; not valid for decisions
        """;

    public string Root { get; init; } = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));

    public string? Results { get; init; }

    public string? Definition { get; init; }

    public bool Quick { get; init; }

    public bool Check { get; init; }

    public bool Estimate { get; init; }

    /// <summary>Only send malformed requests to every subject.</summary>
    public bool Security { get; init; }

    public bool IgnoreNoise { get; init; }

    public IPAddress? Listen { get; init; }

    public IPAddress? Client { get; init; }

    public IPAddress? Server { get; init; }

    public int Port { get; init; } = DefaultControlPort;

    public string Code { get; init; } = "";

    public string? Nginx { get; init; }

    public string[] Subjects { get; init; } = [];

    public string[] Folders { get; init; } = [];

    public string? Output { get; init; }

    public int Round { get; init; } = 1;

    /// <exception cref="ArgumentException">The command line is not valid.</exception>
    public static Options Parse(string[] args)
    {
        if (args.Length == 0 || !Enum.TryParse(args[0], ignoreCase: true, out RunnerCommand command) || char.IsAsciiDigit(args[0][0]))
        {
            throw new ArgumentException("the first word must be local, server, load or report");
        }

        var options = new Options(command);
        for (int i = 1; i < args.Length; i++)
        {
            string name = args[i];
            options = name switch
            {
                "--quick" => options with { Quick = true },
                "--check" => options with { Check = true },
                "--estimate" => options with { Estimate = true },
                "--security" => options with { Security = true },
                "--ignore-noise" => options with { IgnoreNoise = true },
                "--root" => options with { Root = Next() },
                "--results" => options with { Results = Next() },
                "--definition" => options with { Definition = Next() },
                "--listen" => options with { Listen = Address() },
                "--client" => options with { Client = Address() },
                "--server" => options with { Server = Address() },
                "--port" => options with { Port = Number(1, IPEndPoint.MaxPort) },
                "--code" => options with { Code = Next() },
                "--nginx" => options with { Nginx = Path.GetFullPath(Next()) },
                "--subjects" => options with { Subjects = Next().Split(',', StringSplitOptions.RemoveEmptyEntries) },
                "--output" => options with { Output = Next() },
                "--round" => options with { Round = Number(1, 3) },
                _ when command == RunnerCommand.Report && !name.StartsWith('-') => options with { Folders = [.. options.Folders, name] },
                _ => throw new ArgumentException($"unknown option \"{name}\""),
            };

            string Next() => ++i < args.Length ? args[i] : throw new ArgumentException($"{name} needs a value");
            IPAddress Address() => IPAddress.TryParse(Next(), out IPAddress? a) ? a : throw new ArgumentException($"{name} needs an IP address");
            int Number(int min, int max) => int.TryParse(Next(), out int n) && n >= min && n <= max ? n : throw new ArgumentException($"{name} must be from {min} to {max}");
        }

        return options;
    }
}
