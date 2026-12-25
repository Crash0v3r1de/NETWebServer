namespace NETWebServer.PhpHost;

/// <summary>The command line. All settings are in the configuration.</summary>
/// <param name="Pool">The name of the pool.</param>
/// <param name="ConfigPath">The file with the <c>php_pool</c> block.</param>
/// <param name="Prefix">Where relative paths start.</param>
internal sealed record HostOptions(string Pool, string ConfigPath, string Prefix)
{
    public const string Usage = """
        Usage: netwebserver-php-host --pool name -c file [-p prefix] [-t | --dev]
               netwebserver-php-host -v

          --pool name  the php_pool to run
          -c file      the configuration file of the pool
          -p prefix    directory that relative paths start from (default: the directory of the file)
          -t           test the configuration and PHP, then exit
          --dev        run in this terminal under your own account, for development only
          -v           show the version and exit
        """;

    public bool IsTest { get; private init; }

    /// <summary>Started by hand, for development.</summary>
    public bool IsDevelopment { get; private init; }

    /// <summary>Started by the Windows service manager.</summary>
    public bool IsService { get; private init; }

    public static HostOptions? Parse(ReadOnlySpan<string> args, out string? error)
    {
        string? pool = null;
        string? config = null;
        string? prefix = null;
        bool test = false;
        bool development = false;
        bool service = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pool" or "-c" or "-p" when i + 1 == args.Length || args[i + 1].Length == 0:
                    error = $"option {args[i]} needs a value";
                    return null;
                case "--pool":
                    pool = args[++i];
                    break;
                case "-c":
                    config = args[++i];
                    break;
                case "-p":
                    prefix = args[++i];
                    break;
                case "-t":
                    test = true;
                    break;
                case "--dev":
                    development = true;
                    break;
                case "--service" when OperatingSystem.IsWindows():
                    service = true;
                    break;
                default:
                    error = $"unknown option \"{args[i]}\"";
                    return null;
            }
        }

        error = pool is null || config is null ? "--pool and -c are needed"
            : (test ? 1 : 0) + (development ? 1 : 0) + (service ? 1 : 0) > 1 ? "choose only one of -t, --dev and --service"
            : null;
        if (error is not null)
        {
            return null;
        }

        config = Path.GetFullPath(config!);
        return new HostOptions(pool!, config, Path.GetFullPath(prefix ?? Path.GetDirectoryName(config)!)) { IsTest = test, IsDevelopment = development, IsService = service };
    }
}
