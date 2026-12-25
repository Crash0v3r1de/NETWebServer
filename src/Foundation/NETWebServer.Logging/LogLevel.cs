namespace NETWebServer.Logging;

/// <summary>nginx's log levels. A lower number is more serious.</summary>
public enum LogLevel
{
    Emergency = 1,
    Alert,
    Critical,
    Error,
    Warning,
    Notice,
    Info,
    Debug,
}

public static class LogLevels
{
    private static readonly string[] Names = ["", "emerg", "alert", "crit", "error", "warn", "notice", "info", "debug"];

    public static string NameOf(LogLevel level) => Names[(int)level];

    public static bool TryParse(string name, out LogLevel level)
    {
        int index = Array.IndexOf(Names, name);
        level = (LogLevel)index;
        return index > 0;
    }
}

/// <summary>Stable numbers for events, so that they can be searched for and alerted on.</summary>
public enum LogEvent
{
    None = 0,

    // 1000: process
    Starting = 1000,
    Started = 1001,
    Stopping = 1002,
    Stopped = 1003,
    Reloading = 1004,
    Reloaded = 1005,
    ReloadFailed = 1006,
    StartFailed = 1007,
    ConfigurationInvalid = 1010,
    ConfigurationWarning = 1011,
    PlatformLimit = 1020,
    UnhandledError = 1099,

    // 1100: logging
    LogEntriesDropped = 1100,
    LogWriteFailed = 1101,
    MessagesSuppressed = 1102,
    LogsReopened = 1103,

    /// <summary>A value in an access log entry was not the request's own. It was left out. Always a bug in the server.</summary>
    LogEntryInvalid = 1104,

    /// <summary>A line could not be added to the audit log.</summary>
    AuditFailed = 1105,

    ControlFailed = 1110,

    // 2000: connections
    Listening = 2000,
    AcceptFailed = 2002,
    ListeningEnded = 2003,
    ConnectionRefusedLimit = 2010,
    ConnectionRefusedMemory = 2011,
    ConnectionError = 2020,
    ConnectionTimeout = 2021,
    HandshakeFailed = 2030,
    CertificateExpires = 2031,
    CertificateChainKept = 2032,

    // 3000: requests
    RequestRejected = 3000,
    RequestFailed = 3001,
    RequestLimited = 3002,

    /// <summary>A password, key or token was not accepted.</summary>
    AccessDenied = 3003,

    /// <summary>The keys for checking tokens, or the server that decides about access, cannot be reached.</summary>
    AuthorityUnavailable = 3004,

    /// <summary>A copy of a request was not sent.</summary>
    MirrorSkipped = 3005,

    // 4000: servers behind the proxy
    UpstreamFailed = 4000,
    UpstreamUnavailable = 4001,
    UpstreamNotResolved = 4002,
    UpstreamRecovered = 4003,
    RetriesRefused = 4004,

    /// <summary>Something that an application wrote to its error output.</summary>
    ApplicationMessage = 4010,
    ScriptRefused = 4011,

    /// <summary>A file of the cache is not what was written to it.</summary>
    CacheDamaged = 4020,
    CacheFailed = 4021,
    CacheLoaded = 4022,
    CachePurged = 4023,

    // 5000: PHP pools
    PoolStarted = 5000,
    PoolReloaded = 5001,
    PoolStopped = 5002,
    PoolFailed = 5003,
    WorkerCrashed = 5010,
    WorkerNotStarted = 5011,

    /// <summary>A line that PHP itself wrote, usually while it started.</summary>
    WorkerMessage = 5012,

    /// <summary>The web server cannot reach a pool or does not trust it.</summary>
    PoolUnreachable = 5020,
}
