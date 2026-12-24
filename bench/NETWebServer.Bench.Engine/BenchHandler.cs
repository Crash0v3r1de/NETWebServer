using System.Text;
using NETWebServer.Bench.Common;
using NETWebServer.Configuration;
using NETWebServer.Http;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Bench.Engine;

/// <summary>Answers the test endpoints as a normal content handler, whatever engine is below.</summary>
public sealed class BenchHandler : IHttpFeature, IPhaseHandler
{
    private static readonly byte[] ContentType = Encoding.ASCII.GetBytes(Endpoints.ContentType);

    public IReadOnlyList<DirectiveSpec> Directives => [];

    public void Inherit(ConfigScope root)
    {
    }

    public void AddHandlers(ConfigScope server, ConfigScope location, HandlerSet handlers)
    {
        ArgumentNullException.ThrowIfNull(handlers);
        handlers.Add(Phase.Content, this);
    }

    public ValueTask<PhaseResult> HandleAsync(HttpExchange exchange)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        return Answer(exchange, exchange.Path);
    }

    internal static ValueTask<PhaseResult> Answer(HttpExchange exchange, ReadOnlySpan<byte> path)
    {
        if (exchange.Method == HttpMethod.Get && Endpoints.Find(path) is { } body)
        {
            if (body.Length > Endpoints.WriteSlice)
            {
                return WriteLargeAsync(exchange, body);
            }

            exchange.SetResponse(200, ContentType, body);
            return new ValueTask<PhaseResult>(PhaseResult.Done);
        }

        if (exchange.Method == HttpMethod.Post && path.SequenceEqual("/upload"u8))
        {
            return UploadAsync(exchange);
        }

        exchange.SetResponse(404, default, default);
        return new ValueTask<PhaseResult>(PhaseResult.Done);
    }

    private static async ValueTask<PhaseResult> WriteLargeAsync(HttpExchange exchange, ReadOnlyMemory<byte> body)
    {
        exchange.Status = 200;
        exchange.ContentType = ContentType;
        exchange.ContentLength = body.Length;
        while (body.Length > 0)
        {
            int length = Math.Min(body.Length, Endpoints.WriteSlice);
            await exchange.WriteAsync(body[..length]).ConfigureAwait(false);
            body = body[length..];
        }

        return PhaseResult.Done;
    }

    private static async ValueTask<PhaseResult> UploadAsync(HttpExchange exchange)
    {
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(16 * 1024);
        long total = 0;
        try
        {
            int count;
            while ((count = await exchange.ReadBodyAsync(buffer).ConfigureAwait(false)) > 0)
            {
                total += count;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }

        byte[] text = new byte[20];
        System.Buffers.Text.Utf8Formatter.TryFormat(total, text, out int written);
        exchange.SetResponse(200, ContentType, text.AsMemory(0, written));
        return PhaseResult.Done;
    }
}
