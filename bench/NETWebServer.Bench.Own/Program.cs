using NETWebServer.Bench.Common;
using NETWebServer.Bench.Engine;
using NETWebServer.Net;

return await SubjectProgram.RunAsync(args, settings => new OwnSubject(settings));

/// <summary>This project's own engine: its listener, its connections and its parser.</summary>
internal sealed class OwnSubject(SubjectSettings settings) : ISubject
{
    private readonly EngineParts _engine = new(settings);
    private Listener? _listener;

    public long Connections => _engine.Connections.Count;

    public Task StartAsync()
    {
        _listener = new Listener(settings.Listen, settings.Backlog, _engine.Connections, _engine.Endpoint.Create, _engine);
        _listener.Start();
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        _listener?.Dispose();
        await _engine.Connections.CloseAllAsync(TimeSpan.Zero);
        _engine.Dispose();
    }
}
