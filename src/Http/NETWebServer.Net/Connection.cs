namespace NETWebServer.Net;

/// <summary>One client connection as the listener and the shutdown code see it.</summary>
public abstract class Connection
{
    internal Connection? Previous;
    internal Connection? Next;

    /// <summary>Set by the listener. Runs once, after the connection has ended.</summary>
    internal Action<Connection>? Ended;

    /// <summary>A number that is unique in this process, for logs.</summary>
    public long Id { get; internal set; }

    internal UInt128 LimitKey { get; set; }

    internal int Shard { get; set; }

    /// <summary>Serves the connection until it ends. Must handle its own errors and close the transport.</summary>
    protected internal abstract Task RunAsync();

    /// <summary>Closes the connection if it is waiting for a request, and otherwise after the current response.</summary>
    public abstract void CloseWhenIdle();

    /// <summary>Closes the connection now if it is waiting for a request. Returns whether it was.</summary>
    public abstract bool CloseIfIdle();

    public abstract void Abort();
}
