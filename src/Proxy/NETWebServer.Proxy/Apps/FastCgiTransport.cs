using NETWebServer.Net;
using NETWebServer.Protocols.Cgi;
using NETWebServer.Upstream;

namespace NETWebServer.Proxy;

/// <summary>Receives what an application writes to its error output.</summary>
internal interface IErrorOutput
{
    void Add(ReadOnlySpan<byte> text);
}

/// <summary>Takes the response out of FastCGI records.</summary>
internal sealed class FastCgiTransport(Transport inner) : Translator(inner)
{
    private FastCgiDecoder _decoder;
    private bool _ended;

    /// <summary>Where error output goes. Without it, it is dropped.</summary>
    public IErrorOutput? ErrorOutput { get; set; }

    public override async ValueTask<IoResult> ReceiveAsync(Memory<byte> buffer)
    {
        while (!_ended)
        {
            IoResult result = await Inner.ReceiveAsync(buffer).ConfigureAwait(false);
            if (!result.Ok || result.Bytes == 0)
            {
                // Only the last record ends a response. A crashed application just closes the connection.
                return result.Ok ? Failed : result;
            }

            int count = Decode(buffer.Span[..result.Bytes]);
            if (Problem is not null)
            {
                return Failed;
            }

            if (count > 0)
            {
                return new IoResult(count, default);
            }
        }

        return default;
    }

    /// <summary>Moves the response data to the front, and returns how much there is.</summary>
    private int Decode(Span<byte> bytes)
    {
        int kept = 0;
        int start = 0;
        while (true)
        {
            Span<byte> rest = bytes[start..];
            switch (_decoder.Read(rest, out int consumed, out Range data))
            {
                case FastCgiStatus.Output:
                    rest[data].CopyTo(bytes[kept..]);
                    kept += rest[data].Length;
                    break;
                case FastCgiStatus.ErrorText:
                    ErrorOutput?.Add(rest[data]);
                    break;
                case FastCgiStatus.NeedMore:
                    return kept;
                case FastCgiStatus.Done:
                    _ended = true;
                    return kept;
                case FastCgiStatus.Refused:
                    Problem = "it refused the request";
                    return 0;
                default:
                    Problem = "it sent something that is not FastCGI";
                    return 0;
            }

            start += consumed;
        }
    }
}
