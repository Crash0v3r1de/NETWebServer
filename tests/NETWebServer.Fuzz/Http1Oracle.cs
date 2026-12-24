using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Fuzz;

/// <summary>
/// A second, deliberately simple reading of the same rules, written with regular expressions on
/// complete messages. The real parsers must agree with it on every input and at every split.
/// </summary>
internal static partial class Http1Oracle
{
    public const int MaxHeaders = 100;
    public const int MaxHead = 4096;

    /// <summary>Null when the head is refused or incomplete.</summary>
    public static (int Length, string Method, string Target, string Host, long ContentLength, bool Chunked, bool KeepAlive)? Head(byte[] input)
    {
        string text = Encoding.Latin1.GetString(input.AsSpan(0, Math.Min(input.Length, MaxHead)));
        Match m = HeadPattern().Match(text);
        if (!m.Success || m.Length > MaxHead)
        {
            return null;
        }

        string method = m.Groups["method"].Value;
        string target = m.Groups["target"].Value;
        bool http11 = m.Groups["minor"].Value == "1";
        var headers = m.Groups["name"].Captures
            .Zip(m.Groups["value"].Captures, (n, v) => (Name: n.Value.ToLowerInvariant(), Value: v.Value.Trim(' ', '\t')))
            .ToList();
        if (headers.Count > MaxHeaders)
        {
            return null;
        }

        string[] All(string name) => [.. headers.Where(h => h.Name == name).Select(h => h.Value)];
        string[] hosts = All("host");
        string[] lengths = All("content-length");
        string[] codings = All("transfer-encoding");
        string[] expects = All("expect");
        if (hosts.Length > 1 || (hosts.Length == 0 && http11) || hosts.Any(h => !IsHost(h))
            || lengths.Length > 1 || lengths.Any(l => !DigitsPattern().IsMatch(l))
            || codings.Length > 1 || codings.Any(c => !c.Equals("chunked", StringComparison.OrdinalIgnoreCase))
            || (codings.Length == 1 && (lengths.Length > 0 || !http11))
            || expects.Any(e => !e.Equals("100-continue", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        string[] options = [.. All("connection").SelectMany(c => c.Split(',')).Select(o => o.Trim(' ', '\t').ToLowerInvariant()).Where(o => o.Length > 0)];
        if (options.Any(o => !TokenPattern().IsMatch(o)))
        {
            return null;
        }

        string host = hosts.FirstOrDefault() ?? "";
        if (method == "CONNECT")
        {
            if (!IsHost(target) || !PortPattern().IsMatch(target) || (hosts.Length == 1 && !host.Equals(target, StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            host = target;
        }
        else if (target == "*")
        {
            if (method != "OPTIONS")
            {
                return null;
            }
        }
        else if (target[0] != '/')
        {
            Match absolute = AbsolutePattern().Match(target);
            if (!absolute.Success || !IsHost(absolute.Groups[1].Value)
                || (hosts.Length == 1 && !host.Equals(absolute.Groups[1].Value, StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            host = absolute.Groups[1].Value;
        }

        bool keepAlive = !options.Contains("close") && (http11 || options.Contains("keep-alive"));
        long length = lengths.Length == 1 ? long.Parse(lengths[0], CultureInfo.InvariantCulture) : -1;
        return (m.Length, method, target, host, length, codings.Length == 1, keepAlive);
    }

    /// <summary>Null when the body is refused or incomplete.</summary>
    public static (int Length, byte[] Data)? Chunked(byte[] input)
    {
        string text = Encoding.Latin1.GetString(input);
        var data = new StringBuilder();
        int position = 0;
        int extensions = 0;
        while (true)
        {
            Match size = ChunkPattern().Match(text, position);
            if (!size.Success)
            {
                return null;
            }

            position += size.Length;
            extensions += Math.Max(size.Groups[2].Length - 1, 0);
            long length = long.Parse(size.Groups[1].Value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            if (extensions > ChunkedDecoder.MaxExtensionBytes)
            {
                return null;
            }

            if (length == 0)
            {
                Match end = TrailerPattern().Match(text, position);
                return end.Success && end.Length - 1 <= ChunkedDecoder.MaxTrailerBytes
                    ? (position + end.Length, Encoding.Latin1.GetBytes(data.ToString()))
                    : null;
            }

            if (length > text.Length - position - 2 || text[position + (int)length] != '\r' || text[position + (int)length + 1] != '\n')
            {
                return null;
            }

            data.Append(text, position, (int)length);
            position += (int)length + 2;
        }
    }

    private static bool IsHost(string host)
    {
        Match m = HostPattern().Match(host);
        return m.Success && host.Length <= 261 && !m.Groups[1].Value.Contains("..", StringComparison.Ordinal)
            && (!m.Groups[2].Success || int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) is > 0 and <= 65535);
    }

    [GeneratedRegex(@"\A(\r\n)?(?<method>[!#$%&'*+.^_`|~0-9A-Za-z-]+) (?<target>[\x21\x22\x24-\x7E]+) HTTP/1\.(?<minor>[01])\r\n((?<name>[!#$%&'*+.^_`|~0-9A-Za-z-]+):(?<value>[\t\x20-\x7E\x80-\xFF]*)\r\n)*\r\n")]
    private static partial Regex HeadPattern();

    [GeneratedRegex(@"\A([0-9A-Za-z_-][0-9A-Za-z._-]*|\[(?=[^\]]*:[^\]]*:)[0-9A-Fa-f:.]{2,}\])(?::([0-9]{1,5}))?\z")]
    private static partial Regex HostPattern();

    [GeneratedRegex(@":[0-9]{1,5}\z")]
    private static partial Regex PortPattern();

    [GeneratedRegex(@"\A[0-9]{1,18}\z")]
    private static partial Regex DigitsPattern();

    [GeneratedRegex(@"\A[!#$%&'*+.^_`|~0-9A-Za-z-]+\z")]
    private static partial Regex TokenPattern();

    [GeneratedRegex(@"\Ahttps?://([^/?]+)(/.*)?\z", RegexOptions.IgnoreCase)]
    private static partial Regex AbsolutePattern();

    [GeneratedRegex(@"\G([0-9A-Fa-f]{1,15})(;[\t\x20-\x7E\x80-\xFF]*)?\r\n")]
    private static partial Regex ChunkPattern();

    [GeneratedRegex(@"\G([!#$%&'*+.^_`|~0-9A-Za-z-]+:[\t\x20-\x7E\x80-\xFF]*\r\n)*\r\n")]
    private static partial Regex TrailerPattern();
}

/// <summary>Feeds the real parsers in pieces and compares each result with the oracle.</summary>
internal static class Http1Checks
{
    public static void Head(byte[] input, Http1RequestParser parser, ReadOnlySpan<int> splits)
    {
        var expected = Http1Oracle.Head(input);
        ParseStatus status = ParseStatus.NeedMore;
        parser.Reset();
        foreach (int split in splits)
        {
            status = parser.Parse(input.AsSpan(0, Math.Clamp(split, 0, input.Length)), Http1Oracle.MaxHead);
            if (status != ParseStatus.NeedMore)
            {
                break;
            }
        }

        if (status == ParseStatus.NeedMore)
        {
            status = parser.Parse(input, Http1Oracle.MaxHead);
        }

        if (status == ParseStatus.Done != expected is not null)
        {
            Fail($"parser says {status} {parser.Error}, oracle says {(expected is null ? "refuse" : "accept")}", input);
        }

        if (expected is { } e)
        {
            string host = Encoding.Latin1.GetString(parser.Host.In(input));
            string method = Encoding.Latin1.GetString(parser.MethodName.In(input));
            string target = Encoding.Latin1.GetString(parser.Target.In(input));
            var actual = (parser.Consumed, method, target, host, parser.ContentLength, parser.IsChunked, parser.KeepAlive);
            if (actual != e)
            {
                Fail($"parser read {actual}, oracle read {e}", input);
            }

            if (!HttpSyntax.IsTarget(parser.PathAndQuery.In(input)) && parser.PathAndQuery.Length > 0)
            {
                Fail("path has invalid bytes", input);
            }
        }
    }

    public static void Chunked(byte[] input, ReadOnlySpan<int> splits)
    {
        var expected = Http1Oracle.Chunked(input);
        var decoder = new ChunkedDecoder();
        var data = new List<byte>();
        int position = 0;
        ChunkStatus status = ChunkStatus.NeedMore;
        for (int i = 0; i <= splits.Length && status == ChunkStatus.NeedMore; i++)
        {
            int available = i == splits.Length ? input.Length : Math.Clamp(splits[i], position, input.Length);
            while (true)
            {
                ReadOnlySpan<byte> piece = input.AsSpan(position, available - position);
                status = decoder.Read(piece, out int consumed, out Range range);
                position += consumed;
                if (status != ChunkStatus.Data)
                {
                    break;
                }

                if (piece[range].IsEmpty)
                {
                    Fail("data result without data, which could loop forever", input);
                }

                data.AddRange(piece[range]);
            }
        }

        if (status == ChunkStatus.Done != expected is not null)
        {
            Fail($"decoder says {status} {decoder.Error}, oracle says {(expected is null ? "refuse" : "accept")}", input);
        }

        if (expected is { } e && (position != e.Length || !data.SequenceEqual(e.Data)))
        {
            Fail("decoder and oracle read different data", input);
        }
    }

    private static void Fail(string message, byte[] input) =>
        throw new InvalidOperationException($"{message}\ninput: {Convert.ToHexString(input)}\ntext: {Encoding.Latin1.GetString(input).Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)}");
}
