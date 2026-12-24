namespace NETWebServer.Server;

internal enum Command
{
    Run,
    Test,
    Dump,
    Version,
    Help,
}

/// <summary>Command-line options select files and actions only. All settings are in the configuration.</summary>
internal sealed record CommandLine(Command Command, string ConfigPath, string Prefix)
{
    public const string Usage = """
        Usage: netwebserver [-c file] [-p prefix] [-t | -T | -v | -h]

          -c file     configuration file (default: conf/netwebserver.conf under the prefix)
          -p prefix   directory that relative paths start from (default: the program's directory)
          -t          test the configuration and exit
          -T          test the configuration, print it and exit
          -v          show the version and exit
          -h          show this help and exit
        """;

    public static CommandLine? Parse(ReadOnlySpan<string> args, out string? error)
    {
        Command? command = null;
        string? config = null;
        string? prefix = null;
        error = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-c" or "-p" when i + 1 == args.Length || args[i + 1].Length == 0:
                    error = $"option {args[i]} needs a value";
                    return null;
                case "-c":
                    config = args[++i];
                    break;
                case "-p":
                    prefix = args[++i];
                    break;
                case "-t" or "-T" or "-v" or "-h" or "--help":
                    Command chosen = args[i] switch
                    {
                        "-t" => Command.Test,
                        "-T" => Command.Dump,
                        "-v" => Command.Version,
                        _ => Command.Help,
                    };
                    if (command is not null && command != chosen)
                    {
                        error = "choose only one of -t, -T, -v and -h";
                        return null;
                    }

                    command = chosen;
                    break;
                default:
                    error = $"unknown option \"{args[i]}\"";
                    return null;
            }
        }

        string root = Path.GetFullPath(prefix ?? AppContext.BaseDirectory);
        return new CommandLine(command ?? Command.Run, Path.GetFullPath(config ?? Path.Combine(root, "conf", "netwebserver.conf")), root);
    }
}
