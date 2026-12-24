using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http.Features;
using NETWebServer.Bench.Common;
using NETWebServer.Bench.Engine;
using NETWebServer.Core;

namespace NETWebServer.Bench.Kestrel;

/// <summary>Kestrel behind this project's request pipeline, as it would be used in the product.</summary>
internal sealed class IntegratedApplication(SubjectSettings settings) : IHttpApplication<KestrelExchange>
{
    private readonly EngineParts _engine = new(settings);
    private readonly ObjectPool<KestrelExchange> _exchanges = new(() => new KestrelExchange());

    public KestrelExchange CreateContext(IFeatureCollection contextFeatures)
    {
        KestrelExchange exchange = _exchanges.Rent();
        exchange.Begin(contextFeatures);
        exchange.Server = _engine.Http.FindServer(exchange.Host, exchange);
        return exchange;
    }

    public Task ProcessRequestAsync(KestrelExchange context)
    {
        ValueTask<bool> run = _engine.Pipeline.RunAsync(context);
        if (!run.IsCompletedSuccessfully)
        {
            return FinishAsync(run, context);
        }

        return run.Result ? context.CompleteAsync() : throw Incomplete();
    }

    public void DisposeContext(KestrelExchange context, Exception? exception)
    {
        _engine.Pipeline.Log(context);
        context.Release();
        _exchanges.Return(context);
    }

    private static async Task FinishAsync(ValueTask<bool> run, KestrelExchange exchange)
    {
        if (!await run.ConfigureAwait(false))
        {
            throw Incomplete();
        }

        await exchange.CompleteAsync().ConfigureAwait(false);
    }

    /// <summary>Kestrel resets the connection when a handler fails after the response has started.</summary>
    private static IOException Incomplete() => new("The response could not be completed.");
}
