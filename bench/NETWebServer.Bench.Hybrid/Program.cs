using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NETWebServer.Bench.Common;
using NETWebServer.Bench.Engine;
using NETWebServer.Bench.Hybrid;
using NETWebServer.Net;

return await SubjectProgram.RunAsync(args, settings => new HybridSubject(settings));

/// <summary>Kestrel's socket layer below this project's parser and connection code.</summary>
internal sealed class HybridSubject(SubjectSettings settings) : ISubject
{
    private readonly EngineParts _engine = new(settings);
    private IConnectionListener? _listener;
    private Task _accepting = Task.CompletedTask;

    public long Connections => _engine.Connections.Count;

    public async Task StartAsync()
    {
        var factory = new SocketTransportFactory(
            Options.Create(new SocketTransportOptions { Backlog = settings.Backlog }), NullLoggerFactory.Instance);
        _listener = await factory.BindAsync(settings.Listen);
        _accepting = AcceptAsync(_listener);
    }

    public async Task StopAsync()
    {
        await _listener!.UnbindAsync();
        await _accepting;
        await _engine.Connections.CloseAllAsync(TimeSpan.Zero);
        await _listener.DisposeAsync();
        _engine.Dispose();
    }

    private async Task AcceptAsync(IConnectionListener listener)
    {
        while (await listener.AcceptAsync() is { } connection)
        {
            ClientAddress client = ClientAddress.From(connection.RemoteEndPoint);
            if (_engine.Connections.TryReserve(client) != Refusal.None)
            {
                connection.Abort();
                await connection.DisposeAsync();
                continue;
            }

            _engine.Connections.Start(_engine.Endpoint.Create(new PipelinesTransport(connection)), client);
        }
    }
}
