using System.Net.Sockets;
using NETWebServer.Net;

namespace NETWebServer.Upstream;

/// <summary>
/// Stands between a connection and a server that does not speak HTTP/1.1, and turns the server's
/// answers into a form that the connection can read. This class passes everything on unchanged, which is
/// right for servers that answer in that form already.
/// </summary>
public class Translator : Transport
{
    public Translator(Transport inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        Inner = inner;
        Client = inner.Client;
        Local = inner.Local;
    }

    /// <summary>Why the answer cannot be used, if the server broke the rules of its protocol.</summary>
    public string? Problem { get; protected set; }

    /// <summary>Whether the last answer was read to its end, so that the connection can carry another request.</summary>
    public virtual bool CanReuse => false;

    /// <summary>Whether answers are in the CGI form. Otherwise they are complete HTTP/1.1 responses.</summary>
    public virtual bool IsCgi => true;

    /// <summary>Whether the server said that it did not begin with the request, so that repeating it is always safe.</summary>
    public virtual bool WasRefused { get => false; protected set => _ = value; }

    /// <summary>Whether the whole answer is here, so that the rest of the request is of no use.</summary>
    public virtual bool HasFullAnswer => false;

    /// <summary>What followed the body, each as <c>name: value\r\n</c>. Known when the body has ended.</summary>
    public virtual ReadOnlySpan<byte> Trailers => default;

    /// <summary>Called once the connection is open, and before anything is sent. Returns what is wrong, or null.</summary>
    public virtual string? Start() => null;

    protected Transport Inner { get; }

    /// <summary>What to return after setting <see cref="Problem"/>.</summary>
    protected static IoResult Failed => new(0, SocketError.ConnectionReset);

    public override ValueTask<OpenResult> OpenAsync() => Inner.OpenAsync();

    public override ValueTask<IoResult> WaitForDataAsync() => Inner.WaitForDataAsync();

    public override ValueTask<IoResult> ReceiveAsync(Memory<byte> buffer) => Inner.ReceiveAsync(buffer);

    public override ValueTask<IoResult> SendAsync(ReadOnlyMemory<byte> data) => Inner.SendAsync(data);

    public override void AllowBothDirections() => Inner.AllowBothDirections();

    public override bool IsReadable(out bool ended) => Inner.IsReadable(out ended);

    public override ValueTask ShutdownSendAsync() => Inner.ShutdownSendAsync();

    public override void Close() => Inner.Close();

    public override void Abort() => Inner.Abort();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Inner.Dispose();
        }
    }
}
