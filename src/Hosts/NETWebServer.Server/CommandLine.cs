namespace NETWebServer.Server;

internal enum Command
{
    Run,
    Test,
    Dump,
    Send,
    CheckAudit,
    Version,
    Help,
}

/// <summary>Command-line options select files and actions only. All settings are in the configuration.</summary>
internal sealed record CommandLine(Command Command, string ConfigPath, string Prefix)
{
    /// <summary>What to tell the running server, for <see cref="Command.Send"/>.</summary>
    public ServerCommand Signal { get; private init; }

    /// <summary>What to delete, if the command is <c>purge</c>.</summary>
    public PurgeRequest? Purge { get; private init; }

    /// <summary>The files for <see cref="Command.CheckAudit"/>, oldest first.</summary>
    public IReadOnlyList<string> AuditFiles { get; private init; } = [];

    /// <summary>Started by the Windows service manager.</summary>
    public bool IsService { get; private init; }

    public const string Usage = """
        Usage: netwebserver [-c file] [-p prefix] [-t | -T | -s command | -v | -h]
               netwebserver --check-audit file...

          -c file     configuration file (default: conf/netwebserver.conf under the prefix)
          -p prefix   directory that relative paths start from (default: the program's directory)
          -t          test the configuration and exit
          -T          test the configuration, print it and exit
          -s command  tell the running server to do something and wait for the result:
                      reload   use the changed configuration; if it is not valid, keep the old one
                      reopen   open the log files again, after another program moved them
                      quit     finish the requests in progress, then stop
                      stop     stop at once
                      purge CACHE all | key TEXT | prefix TEXT | tag TEXT
                               delete responses from a cache; the text is what the client
                               asked for, such as http://www.example.com/page
          -v          show the version and exit
          -h          show this help and exit
          --check-audit file...
                      check that audit logs were not changed; give the oldest file first
        """;

    public static CommandLine? Parse(ReadOnlySpan<string> args, out string? error)
    {
        Command? command = null;
        string? config = null;
        string? prefix = null;
        ServerCommand signal = default;
        PurgeRequest? purge = null;
        bool service = false;
        error = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--check-audit":
                    if (command is not null || i + 1 == args.Length)
                    {
                        error = "--check-audit needs files, and goes alone";
                        return null;
                    }

                    return new CommandLine(Command.CheckAudit, "", "") { AuditFiles = args[(i + 1)..].ToArray() };
                case "--service" when OperatingSystem.IsWindows():
                    service = true;
                    break;
                case "-c" or "-p" or "-s" when i + 1 == args.Length || args[i + 1].Length == 0:
                    error = $"option {args[i]} needs a value";
                    return null;
                case "-c":
                    config = args[++i];
                    break;
                case "-p":
                    prefix = args[++i];
                    break;
                case "-s" when args[i + 1] == "purge" && command is null:
                    int count = i + 3 < args.Length && args[i + 3] == "all" ? 2 : 3;
                    purge = args.Length - i - 2 < count ? null : PurgeRequest.Parse(PurgeRequest.Word + string.Join(' ', args.Slice(i + 2, count)));
                    if (purge is null)
                    {
                        error = PurgeRequest.Usage;
                        return null;
                    }

                    command = Command.Send;
                    signal = ServerCommand.Purge;
                    i += 1 + count;
                    break;
                case "-s" when !Commands.TryParse(args[i + 1], out signal):
                    error = $"unknown command \"{args[i + 1]}\"; use reload, reopen, quit, stop or purge";
                    return null;
                case "-t" or "-T" or "-s" or "-v" or "-h" or "--help":
                    Command chosen = args[i] switch
                    {
                        "-t" => Command.Test,
                        "-T" => Command.Dump,
                        "-s" => Command.Send,
                        "-v" => Command.Version,
                        _ => Command.Help,
                    };
                    if (command is not null && (command != chosen || chosen == Command.Send))
                    {
                        error = "choose only one of -t, -T, -s, -v and -h";
                        return null;
                    }

                    command = chosen;
                    i += chosen == Command.Send ? 1 : 0;
                    break;
                default:
                    error = $"unknown option \"{args[i]}\"";
                    return null;
            }
        }

        string root = Path.GetFullPath(prefix ?? AppContext.BaseDirectory);
        return new CommandLine(command ?? Command.Run, Path.GetFullPath(config ?? Path.Combine(root, "conf", "netwebserver.conf")), root) { Signal = signal, Purge = purge, IsService = service };
    }
}
