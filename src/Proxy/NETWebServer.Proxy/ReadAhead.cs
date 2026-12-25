using NETWebServer.Core;
using NETWebServer.Http;
using NETWebServer.Upstream;

namespace NETWebServer.Proxy;

/// <summary>
/// Reads a response faster than the client takes it, up to a fixed number of buffers, so that the
/// other server is free again sooner. When all are full, reading stops until the client has caught up.
/// </summary>
internal static class ReadAhead
{
    public static async ValueTask CopyAsync(HttpExchange exchange, UpstreamConnection connection, ProxyRequest request, int maxBuffers, long timeoutMs)
    {
        var filled = new Queue<(BufferLease Buffer, int Length)>();
        Task<ReadOnlyMemory<byte>>? reading = null;
        Task? writing = null;
        (BufferLease Buffer, int Length) sending = default;
        bool ended = false;
        try
        {
            while (true)
            {
                if (!ended && reading is null && filled.Count < maxBuffers - 1)
                {
                    reading = connection.ReadBodyAsync(timeoutMs).AsTask();
                }

                if (writing is null && filled.TryDequeue(out sending))
                {
                    writing = exchange.WriteAsync(sending.Buffer.Memory[..sending.Length]).AsTask();
                }

                if (reading is null && writing is null)
                {
                    return;
                }

                if (writing is null)
                {
                    // The client is not being written to, so it can be watched.
                    request.StartWatching();
                    await ((Task)reading!).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    request.StopWatching();
                }
                else
                {
                    await (reading is null ? writing : Task.WhenAny(reading, writing)).ConfigureAwait(false);
                }

                if (writing is { IsCompleted: true })
                {
                    await writing.ConfigureAwait(false);
                    writing = null;
                    sending.Buffer.Return();
                    sending = default;
                }

                if (reading is { IsCompleted: true })
                {
                    ReadOnlyMemory<byte> part = await reading.ConfigureAwait(false);
                    reading = null;
                    ended = part.IsEmpty;
                    if (connection.Problem != UpstreamProblem.None)
                    {
                        throw new UpstreamFailure(connection.Problem, connection.Reason!);
                    }

                    request.CountBody(part.Length);
                    Add(exchange, filled, part);
                }
            }
        }
        finally
        {
            // Nothing may use a buffer after it is given back.
            if (reading is not null)
            {
                connection.Abort();
                await ((Task)reading).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            if (writing is not null)
            {
                await writing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            sending.Buffer.Return();
            while (filled.TryDequeue(out (BufferLease Buffer, int Length) rest))
            {
                rest.Buffer.Return();
            }
        }
    }

    /// <summary>Copies a part, because the connection uses its buffer again.</summary>
    private static void Add(HttpExchange exchange, Queue<(BufferLease Buffer, int Length)> filled, ReadOnlyMemory<byte> part)
    {
        while (!part.IsEmpty)
        {
            BufferLease buffer = RequestBody.Rent(exchange);
            int count = Math.Min(part.Length, buffer.Length);
            part[..count].CopyTo(buffer.Memory);
            filled.Enqueue((buffer, count));
            part = part[count..];
        }
    }
}
