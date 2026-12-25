using System.Globalization;
using System.Text;
using NETWebServer.Core;
using NETWebServer.Http;
using NETWebServer.Logging;
using NETWebServer.Protocols.Cgi;
using NETWebServer.Protocols.Http1;
using NETWebServer.Upstream;
using HttpMethod = NETWebServer.Protocols.Http1.HttpMethod;

namespace NETWebServer.Proxy;

/// <summary>The part for servers that do not speak HTTP.</summary>
internal sealed partial class ProxyRequest : IErrorOutput
{
    private const int MaxHeaderName = 200;

    /// <summary>The most error output that is logged for one request.</summary>
    private const int MaxErrorOutput = 8 * 1024;

    private int _errorOutputBytes;

    /// <summary>Answers without asking the other server, if the request must not reach it.</summary>
    private bool RefuseEarly(AppSettings app)
    {
        if (app.Key is not null)
        {
            if (_exchange.Method is HttpMethod.Get or HttpMethod.Head || _exchange.IsMethodReplaced)
            {
                return false;
            }

            ErrorPages.Set(_exchange, 405);
            _exchange.AddHeader("Allow"u8, "GET, HEAD"u8);
            return true;
        }

        if (app.CheckedScript is null)
        {
            return false;
        }

        ReadOnlySpan<byte> script = app.CheckedScript.Evaluate(_exchange).Span;
        if (ScriptCheck.Refuse(script, app.DocumentRoot!.Evaluate(_exchange).Span, app.ScriptExtensions, app.DeniedFolders) is not { } reason)
        {
            return false;
        }

        ErrorLog log = _exchange.Services.Log;
        if (log.IsEnabled(LogLevel.Error))
        {
            log.Write(LogLevel.Error, LogEvent.ScriptRefused,
                $"the script \"{Encoding.UTF8.GetString(script)}\" was not run: {reason}, client {_exchange.Client}");
        }

        ErrorPages.Set(_exchange, 404);
        return true;
    }

    /// <summary>Writes the request in the form of the protocol. Returns false if the buffer is too small.</summary>
    private bool TryWriteApp(AppSettings app, Span<byte> buffer, bool sendsBody, out Range range)
    {
        _mayKeep = true;
        _wantsUpgrade = false;
        if (app.Protocol is not { } protocol)
        {
            byte[] key = MemcachedReply.MakeKey(app.Key!.Evaluate(_exchange).Span);
            if (key.Length == 0)
            {
                throw new HttpFailure(500, "\"$memcached_key\" is empty");
            }

            var command = new ByteWriter(buffer);
            command.Append("get "u8);
            command.Append(key);
            command.Append("\r\n"u8);
            range = ..command.Length;
            return !command.Truncated;
        }

        var encoder = new CgiEncoder(buffer, protocol);

        // SCGI wants the length first. It is always that of the body that really follows.
        Span<byte> digits = stackalloc byte[20];
        (sendsBody ? _body.Length : 0).TryFormat(digits, out int count, default, CultureInfo.InvariantCulture);
        encoder.Add("CONTENT_LENGTH"u8, digits[..count]);
        if (protocol == CgiProtocol.Scgi)
        {
            encoder.Add("SCGI"u8, "1"u8);
        }

        foreach (AppParameter parameter in app.Parameters)
        {
            var value = new ByteWriter(encoder.BeginValue(parameter.NameBytes));
            if (_exchange.IsMethodReplaced && parameter.NameBytes.AsSpan().SequenceEqual("REQUEST_METHOD"u8))
            {
                value.Append("GET"u8);
            }
            else
            {
                parameter.Value.Write(_exchange, ref value);
            }

            if (value.Truncated || encoder.IsFull)
            {
                range = default;
                return false;
            }

            if (value.Written.Contains((byte)0))
            {
                throw new HttpFailure(400, "a parameter for the application contains a zero byte");
            }

            if (value.Length > 0 || !parameter.IfNotEmpty)
            {
                encoder.EndValue(value.Length);
            }
        }

        if (_settings.PassHeaders)
        {
            WriteHeaderParameters(app, ref encoder);
        }

        WriteConditions(ref encoder);
        range = encoder.Finish(app.Modifier1, app.Modifier2);
        return !encoder.IsFull;
    }

    /// <summary>Turns <c>X-Name</c> into <c>HTTP_X_NAME</c>.</summary>
    private void WriteHeaderParameters(AppSettings app, ref CgiEncoder encoder)
    {
        Span<byte> name = stackalloc byte[MaxHeaderName + 5];
        for (int i = 0; i < _exchange.RequestHeaderCount && !encoder.IsFull; i++)
        {
            RequestHeader header = _exchange.GetRequestHeader(i);
            if (!MayBecomeParameter(header))
            {
                continue;
            }

            int length = MakeName(header.Name, name);
            if (app.Sets(name[..length]) || IsRepeated(i))
            {
                continue;
            }

            var value = new ByteWriter(encoder.BeginValue(name[..length]));
            value.Append(header.Value);
            for (int j = i + 1; j < _exchange.RequestHeaderCount; j++)
            {
                RequestHeader other = _exchange.GetRequestHeader(j);
                if (!IsSameParameter(header.Name, other.Name) || !MayBecomeParameter(other))
                {
                    continue;
                }

                if (!Ascii.EqualsIgnoreCase(header.Name, other.Name))
                {
                    // "X-User" and "X_User": the application could not tell which one it got.
                    throw new HttpFailure(400, "two different headers have the same name for the application");
                }

                // As one header with several values (RFC 9110, 5.3), except for cookies.
                value.Append(Ascii.EqualsIgnoreCase(header.Name, "cookie"u8) ? "; "u8 : ", "u8);
                value.Append(other.Value);
            }

            encoder.EndValue(value.Truncated ? int.MaxValue / 2 : value.Length);
        }
    }

    private bool MayBecomeParameter(RequestHeader header)
    {
        if (!MayCross(header) || header.Known == KnownHeader.ContentType

            // PHP takes this one as a sign that the web server has checked the request (CVE-2024-8927).
            || IsSameParameter(header.Name, "redirect-status"u8))
        {
            return false;
        }

        return header.Name.Length <= MaxHeaderName ? true : throw new HttpFailure(400, "the name of a header is too long for the application");
    }

    private bool IsRepeated(int index)
    {
        ReadOnlySpan<byte> name = _exchange.GetRequestHeader(index).Name;
        for (int i = 0; i < index; i++)
        {
            RequestHeader earlier = _exchange.GetRequestHeader(i);
            if (IsSameParameter(earlier.Name, name) && MayBecomeParameter(earlier))
            {
                return true;
            }
        }

        return false;
    }

    private static int MakeName(ReadOnlySpan<byte> header, Span<byte> name)
    {
        "HTTP_"u8.CopyTo(name);
        for (int i = 0; i < header.Length; i++)
        {
            name[5 + i] = ToParameter(header[i]);
        }

        return 5 + header.Length;
    }

    private static bool IsSameParameter(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }

        for (int i = 0; i < a.Length; i++)
        {
            if (ToParameter(a[i]) != ToParameter(b[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static byte ToParameter(byte b) => b switch
    {
        (byte)'-' => (byte)'_',
        >= (byte)'a' and <= (byte)'z' => (byte)(b - 32),
        _ => b,
    };

    /// <summary>memcached stores bytes only, so their type comes from the path and the flags.</summary>
    private void DescribeValue(AppSettings app, UpstreamConnection connection)
    {
        if (_exchange.Location.Find<IContentTypes>() is { } types)
        {
            _exchange.ContentType = types.TypeOf(_exchange);
        }

        if (app.GzipFlag != 0 && Find(connection, MemcachedTransport.FlagsHeader) is { } text
            && uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out uint flags) && (flags & app.GzipFlag) != 0)
        {
            _exchange.AddHeader("Content-Encoding"u8, "gzip"u8);
        }
    }

    /// <summary>uWSGI just closes the connection if the parameters are larger than its buffer.</summary>
    private string HintFor(UpstreamConnection connection) =>
        _settings.App?.Protocol == CgiProtocol.Uwsgi && _headLength > 4096 && connection.BytesReceived == 0
            ? $" (the request has {_headLength} bytes of parameters; uWSGI needs a \"buffer-size\" that is larger, and its default is 4096)"
            : "";

    void IErrorOutput.Add(ReadOnlySpan<byte> text)
    {
        text = text.TrimEnd("\r\n"u8);
        text = text[..Math.Min(text.Length, MaxErrorOutput - _errorOutputBytes)];
        ErrorLog log = _exchange.Services.Log;
        if (text.IsEmpty || !log.IsEnabled(LogLevel.Error))
        {
            return;
        }

        _errorOutputBytes += text.Length;
        log.Write(LogLevel.Error, LogEvent.ApplicationMessage,
            $"\"{_use.Settings.Name}\" reports: {Encoding.UTF8.GetString(text)}, client {_exchange.Client}, request \"{Encoding.Latin1.GetString(_exchange.MethodName)} {Encoding.Latin1.GetString(_exchange.RawTarget)}\"");
    }
}
