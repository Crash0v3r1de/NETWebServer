using System.Buffers.Text;
using System.IO.Pipelines;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using NETWebServer.Bench.Common;

namespace NETWebServer.Bench.Kestrel;

/// <summary>The smallest handler: it uses Kestrel's features directly, without an HttpContext.</summary>
internal sealed class BareApplication : IHttpApplication<IFeatureCollection>
{
    public IFeatureCollection CreateContext(IFeatureCollection contextFeatures) => contextFeatures;

    public void DisposeContext(IFeatureCollection context, Exception? exception)
    {
    }

    public Task ProcessRequestAsync(IFeatureCollection context)
    {
        IHttpRequestFeature request = context.GetRequiredFeature<IHttpRequestFeature>();
        IHttpResponseFeature response = context.GetRequiredFeature<IHttpResponseFeature>();
        if (request.Method == "GET" && Endpoints.Find(request.Path) is { } body)
        {
            response.Headers.ContentType = Endpoints.ContentType;
            response.Headers.ContentLength = body.Length;
            PipeWriter writer = context.GetRequiredFeature<IHttpResponseBodyFeature>().Writer;
            return body.Length <= Endpoints.WriteSlice ? WriteSmall(writer, body) : WriteLargeAsync(writer, body);
        }

        if (request.Method == "POST" && request.Path == "/upload")
        {
            return UploadAsync(context, response);
        }

        response.StatusCode = StatusCodes.Status404NotFound;
        response.Headers.ContentLength = 0;
        return Task.CompletedTask;
    }

    private static Task WriteSmall(PipeWriter writer, byte[] body)
    {
        ValueTask<FlushResult> write = writer.WriteAsync(body);
        if (!write.IsCompletedSuccessfully)
        {
            return write.AsTask();
        }

        // The usual case. AsTask would allocate a task for every request.
        _ = write.Result;
        return Task.CompletedTask;
    }

    private static async Task WriteLargeAsync(PipeWriter writer, ReadOnlyMemory<byte> body)
    {
        while (body.Length > 0)
        {
            int length = Math.Min(body.Length, Endpoints.WriteSlice);
            FlushResult result = await writer.WriteAsync(body[..length]);
            if (result.IsCompleted)
            {
                return;
            }

            body = body[length..];
        }
    }

    private static async Task UploadAsync(IFeatureCollection context, IHttpResponseFeature response)
    {
        PipeReader reader = context.GetRequiredFeature<IRequestBodyPipeFeature>().Reader;
        long total = 0;
        while (true)
        {
            ReadResult result = await reader.ReadAsync();
            total += result.Buffer.Length;
            reader.AdvanceTo(result.Buffer.End);
            if (result.IsCompleted)
            {
                break;
            }
        }

        PipeWriter writer = context.GetRequiredFeature<IHttpResponseBodyFeature>().Writer;
        response.Headers.ContentType = Endpoints.ContentType;
        response.Headers.ContentLength = Digits(total);
        Utf8Formatter.TryFormat(total, writer.GetSpan(20), out int written);
        writer.Advance(written);
        await writer.FlushAsync();
    }

    private static int Digits(long value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture).Length;
}
