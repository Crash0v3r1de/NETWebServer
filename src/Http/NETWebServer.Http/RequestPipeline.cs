using NETWebServer.Logging;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Http;

/// <summary>Takes a request through the phases and always leaves a response, or an aborted connection.</summary>
/// <remarks>Only the engine comparison in <c>bench/</c> replaces <see cref="RunAsync"/>, to measure the engine alone.</remarks>
public class RequestPipeline(ErrorLog log)
{
    /// <summary>
    /// Handles a request whose server is already chosen. Returns false if the connection must be
    /// aborted, because the response had started and cannot be completed.
    /// </summary>
    public virtual ValueTask<bool> RunAsync(HttpExchange exchange)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        exchange.Location = exchange.Server.Root;
        if (exchange.Method == HttpMethod.Connect)
        {
            // The server is not a forward proxy.
            ErrorPages.Set(exchange, 405);
            return new ValueTask<bool>(true);
        }

        // "OPTIONS *" has no path. It is about the server and gets its default location.
        if (exchange.PathAndQuery.IsEmpty || !exchange.NormalizePath())
        {
            ErrorPages.Set(exchange, exchange.PathAndQuery.IsEmpty ? 405 : 400);
            return new ValueTask<bool>(true);
        }

        exchange.Location = exchange.Server.FindLocation(exchange.Path);
        if (exchange.RequestContentLength > exchange.Location.MaxBodyBytes)
        {
            // Known from the head, so no handler runs and no body is read.
            ErrorPages.Set(exchange, 413);
            return new ValueTask<bool>(true);
        }

        return RunPhasesAsync(exchange);
    }

    /// <summary>Writes the access log entry. Call it once, after the response has been sent or has failed.</summary>
    public void Log(HttpExchange exchange)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        foreach (AccessLog accessLog in (exchange.Location ?? exchange.Server.Root).AccessLogs)
        {
            try
            {
                if (!accessLog.Write(exchange))
                {
                    log.Write(LogLevel.Critical, LogEvent.LogEntryInvalid,
                        $"connection {exchange.ConnectionId}, request {exchange.ConnectionRequests}: a value was not this request's own and was left out of the access log");
                }
            }
            catch (Exception e)
            {
                log.Write(LogLevel.Critical, LogEvent.LogWriteFailed, "the access log failed", e);
            }
        }
    }

    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> RunPhasesAsync(HttpExchange exchange)
    {
        try
        {
            foreach (IPhaseHandler handler in exchange.Location.Handlers)
            {
                if (await handler.HandleAsync(exchange).ConfigureAwait(false) == PhaseResult.Done)
                {
                    return true;
                }
            }

            if (!exchange.HasStarted && exchange.Status == 0)
            {
                ErrorPages.Set(exchange, 404);
            }

            return true;
        }
        catch (HttpFailure e)
        {
            log.Write(LogLevel.Info, LogEvent.RequestRejected, $"client {exchange.Client}: {e.Message}");
            return Fail(exchange, e.Status);
        }
        catch (Exception e)
        {
            log.Write(LogLevel.Critical, LogEvent.RequestFailed, "a request failed because of an error in the server", e);
            return Fail(exchange, 500);
        }
    }

    private static bool Fail(HttpExchange exchange, int status)
    {
        if (exchange.HasStarted)
        {
            return false;
        }

        ErrorPages.Set(exchange, status);
        return true;
    }
}
