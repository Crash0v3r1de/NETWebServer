using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NETWebServer.Bench.Common;

namespace NETWebServer.Bench.Kestrel;

/// <summary>
/// Kestrel started directly. There is no host, so it reads no <c>appsettings.json</c> and no
/// environment variables.
/// </summary>
internal sealed class KestrelSubject<TContext> : ISubject
    where TContext : notnull
{
    private readonly KestrelServer _server;
    private readonly IHttpApplication<TContext> _application;
    private readonly int _connectionsMax;
    private long _connections;

    public KestrelSubject(SubjectSettings settings, IHttpApplication<TContext> application)
    {
        _application = application;
        _connectionsMax = settings.ConnectionsMax;
        var options = new KestrelServerOptions { AddServerHeader = false };
        KestrelServerLimits limits = options.Limits;
        limits.MaxRequestHeadersTotalSize = settings.RequestHeaderMax;
        limits.MaxRequestLineSize = Math.Min(limits.MaxRequestLineSize, settings.RequestHeaderMax);
        limits.MaxRequestHeaderCount = settings.HeaderCountMax;
        limits.RequestHeadersTimeout = settings.HeaderTimeout;
        limits.KeepAliveTimeout = settings.KeepAliveTimeout;
        limits.MaxRequestBodySize = settings.BodyMax;
        options.Listen(settings.Listen, listen =>
        {
            listen.Protocols = HttpProtocols.Http1;
            listen.Use(CountConnections);
        });

        var transport = new SocketTransportFactory(
            Options.Create(new SocketTransportOptions { Backlog = settings.Backlog }), NullLoggerFactory.Instance);
        _server = new KestrelServer(Options.Create(options), transport, NullLoggerFactory.Instance);
    }

    public long Connections => Interlocked.Read(ref _connections);

    public Task StartAsync() => _server.StartAsync(_application, CancellationToken.None);

    public async Task StopAsync()
    {
        // Open connections are cut at once: the measurements are over by now.
        await _server.StopAsync(new CancellationToken(canceled: true));
        _server.Dispose();
    }

    /// <summary>
    /// Replaces Kestrel's own MaxConcurrentConnections, which does the same work but does not show
    /// the count. The memory per connection is therefore the same as with Kestrel's limit.
    /// </summary>
    private ConnectionDelegate CountConnections(ConnectionDelegate next) => async connection =>
    {
        try
        {
            if (Interlocked.Increment(ref _connections) > _connectionsMax)
            {
                connection.Abort();
                return;
            }

            await next(connection);
        }
        finally
        {
            Interlocked.Decrement(ref _connections);
        }
    };
}
