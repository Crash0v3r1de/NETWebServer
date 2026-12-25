using System.Runtime.CompilerServices;
using System.Text;
using NETWebServer.Logging;
using NETWebServer.Net.Tls;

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
        if (exchange.Tls is { } tls && !IsClientAccepted(exchange, tls))
        {
            // The answer is set. Nothing else about the request matters.
        }
        else if (exchange.Method == Protocols.Http1.HttpMethod.Connect)
        {
            // The server is not a forward proxy.
            ErrorPages.Set(exchange, 405);
        }
        else if (exchange.PathAndQuery.IsEmpty)
        {
            // "OPTIONS *" has no path. It is about the server and gets its default location.
            ErrorPages.Set(exchange, 405);
        }
        else if (!exchange.NormalizePath())
        {
            ErrorPages.Set(exchange, 400);
        }

        return RunPhasesAsync(exchange);
    }

    /// <summary>Handles what the server asks for itself. The path is set already.</summary>
    internal ValueTask<bool> RunSubRequestAsync(SubRequest exchange)
    {
        exchange.Location = exchange.Server.Root;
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

    /// <summary>Refuses a request whose client certificate does not satisfy the server it asks for.</summary>
    private bool IsClientAccepted(HttpExchange exchange, ITlsConnection tls)
    {
        TlsServer? wanted = exchange.Server.Tls;
        if (wanted is null || wanted.ClientPolicy != tls.Server.ClientPolicy)
        {
            // The certificate was asked for and checked by the rules of another server.
            log.Write(LogLevel.Info, LogEvent.RequestRejected, $"client {exchange.Client} asked for a server with other rules for client certificates than \"{tls.ServerName}\"");
            ErrorPages.Set(exchange, 421);
            return false;
        }

        bool refused = wanted.Verification switch
        {
            ClientVerification.On => !tls.IsClientVerified,
            ClientVerification.Optional => tls.ClientProblem is not null,
            _ => false,
        };
        if (refused)
        {
            log.Write(LogLevel.Info, LogEvent.RequestRejected, $"client {exchange.Client} sent {(tls.ClientProblem is null ? "no certificate" : "a certificate that is not valid: " + tls.ClientProblem)}");
            ErrorPages.Set(exchange, 400);
        }

        return !refused;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> RunPhasesAsync(HttpExchange exchange)
    {
        // A request that was refused above has its answer, but may still get an error page.
        PhaseResult result = exchange.Status == 0 ? PhaseResult.Restart : PhaseResult.Done;
        IPhaseHandler[] handlers = [];
        int next = 0;
        while (true)
        {
            try
            {
                while (true)
                {
                    if (result == PhaseResult.Next)
                    {
                        result = next < handlers.Length
                            ? await handlers[next++].HandleAsync(exchange).ConfigureAwait(false)
                            : AfterLast(exchange, handlers);
                    }

                    switch (result)
                    {
                        case PhaseResult.Done:
                            if (exchange.DropConnection)
                            {
                                return false;
                            }

                            if (exchange.HasStarted)
                            {
                                return true;
                            }

                            if (TryErrorPage(exchange))
                            {
                                result = PhaseResult.Restart;
                                continue;
                            }

                            exchange.PrepareHead();
                            return true;

                        case PhaseResult.Restart when exchange.NamedLocation is null:
                            handlers = exchange.Server.Handlers;
                            next = 0;

                            // Most servers have no handlers of their own.
                            result = handlers.Length == 0 ? EnterLocation(exchange) : PhaseResult.Next;
                            break;

                        case PhaseResult.Restart or PhaseResult.FindLocation:
                            result = EnterLocation(exchange);
                            break;
                    }

                    if (result == PhaseResult.EnterLocation)
                    {
                        handlers = exchange.Location.Handlers;
                        next = 0;
                        result = PhaseResult.Next;
                    }
                }
            }
            catch (HttpFailure e)
            {
                log.Write(LogLevel.Info, LogEvent.RequestRejected, $"client {exchange.Client}: {e.Message}");
                if (!Fail(exchange, e.Status))
                {
                    return false;
                }
            }
            catch (Exception e)
            {
                log.Write(LogLevel.Critical, LogEvent.RequestFailed, "a request failed because of an error in the server", e);
                if (!Fail(exchange, 500))
                {
                    return false;
                }
            }

            if (exchange.InErrorPage)
            {
                // The error page failed as well. No feature may touch this answer any more.
                exchange.SkipFilters();
                return true;
            }

            exchange.FailedOnce = true;
            result = PhaseResult.Done;
        }
    }

    private static PhaseResult AfterLast(HttpExchange exchange, IPhaseHandler[] handlers)
    {
        if (handlers == exchange.Server.Handlers && handlers.Length > 0)
        {
            return EnterLocation(exchange);
        }

        if (!exchange.HasStarted && exchange.Status == 0)
        {
            ErrorPages.Set(exchange, 404);
        }

        return PhaseResult.Done;
    }

    private static PhaseResult EnterLocation(HttpExchange exchange)
    {
        if (exchange.NamedLocation is { } name)
        {
            exchange.NamedLocation = null;
            exchange.Location = exchange.Server.FindNamed(name)
                ?? throw new HttpFailure(500, $"there is no location \"{name}\"");
        }
        else
        {
            exchange.Location = exchange.Server.FindLocation(exchange);
            if (exchange.Location.IsInternal && !exchange.IsInternal)
            {
                // The same answer as for something that does not exist.
                ErrorPages.Set(exchange, 404);
                return PhaseResult.Done;
            }
        }

        exchange.IsPathOfLocation = true;
        if (exchange.RequestContentLength > exchange.Location.MaxBodyBytes && !exchange.InErrorPage)
        {
            // Known from the head, so no handler runs and no body is read.
            ErrorPages.Set(exchange, 413);
            return PhaseResult.Done;
        }

        return PhaseResult.EnterLocation;
    }

    /// <summary>Goes to the page that <c>error_page</c> names for this status, if there is one.</summary>
    private static bool TryErrorPage(HttpExchange exchange)
    {
        if (exchange.InErrorPage || !exchange.IsBuiltInPage)
        {
            return false;
        }

        // A loop, because a lambda here would allocate for every request.
        ErrorPageRule? rule = null;
        foreach (ErrorPageRule page in exchange.Location.ErrorPages)
        {
            if (page.Status == exchange.Status)
            {
                rule = page;
                break;
            }
        }

        if (rule is null)
        {
            return false;
        }

        exchange.InErrorPage = true;
        ReadOnlyMemory<byte> target = rule.Target.Evaluate(exchange, UriEscaping.None);
        if (HttpCoreSettings.IsUrl(target.Span))
        {
            ErrorPages.Set(exchange, rule.Answer is 301 or 302 or 303 or 307 or 308 ? rule.Answer.Value : 302);
            exchange.AddHeader("Location"u8, target.Span);
            return false;
        }

        exchange.StatusOverride = rule.Answer ?? exchange.Status;
        if (target.Span[0] == '@')
        {
            exchange.RedirectTo(Encoding.UTF8.GetString(target.Span));
            return true;
        }

        exchange.UseGet();
        int query = target.Span.IndexOf((byte)'?');
        exchange.Redirect(query < 0 ? target.Span : target.Span[..query], query < 0 ? default : target[(query + 1)..]);
        return true;
    }

    private static bool Fail(HttpExchange exchange, int status)
    {
        if (exchange.HasStarted)
        {
            return false;
        }

        bool again = exchange.FailedOnce;
        ErrorPages.Set(exchange, status);
        if (again)
        {
            exchange.InErrorPage = true;
        }

        return true;
    }
}
