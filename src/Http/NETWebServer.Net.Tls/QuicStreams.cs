#pragma warning disable CA1416 // Used only where QUIC exists.
using System.Net.Quic;
using System.Reflection;

namespace NETWebServer.Net.Tls;

/// <summary>Closes QUIC streams without losing memory.</summary>
public static class QuicStreams
{
    // .NET 10 frees a copy of this structure that it made before the first write, so the memory that
    // the write asked for stays: 32 bytes for each stream, for ever. .NET 11 has a class here. If a
    // later version has no such field, nothing is done.
    private static readonly FieldInfo? s_sendBuffers = typeof(QuicStream).GetField("_sendBuffers", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>Closes the stream and frees what .NET forgets. Nobody may write to it any more.</summary>
    public static async Task CloseAsync(QuicStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        // Afterwards MsQuic has reported the end of the stream and does not use the memory any more.
        await stream.DisposeAsync().ConfigureAwait(false);
        if (s_sendBuffers is { FieldType.IsValueType: true } field && field.GetValue(stream) is IDisposable buffers)
        {
            // Put back as empty, so that nothing is freed twice.
            buffers.Dispose();
            field.SetValue(stream, buffers);
        }
    }
}
