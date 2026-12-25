namespace NETWebServer.Http.Server;

/// <summary>
/// When a busy HTTP/2 or HTTP/3 connection is ended for a new one. Chrome fails a request that it starts
/// in the moment in which it learns that the connection ends, and does not repeat it.
/// </summary>
internal static class QuietMoment
{
    /// <summary>The connection ends after this time without a new request. Those in progress do not matter.</summary>
    public const long Ms = 100;

    /// <summary>A connection that is never quiet ends after this time all the same.</summary>
    public const long MaxWaitMs = 10_000;
}
