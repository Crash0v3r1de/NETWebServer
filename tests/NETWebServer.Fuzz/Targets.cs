using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using NETWebServer.Cache;
using NETWebServer.Configuration;
using NETWebServer.Core;
using NETWebServer.Protocols.Cgi;
using NETWebServer.Protocols.Dns;
using NETWebServer.Protocols.Http1;
using NETWebServer.Protocols.Http2;
using NETWebServer.Protocols.Http3;
using NETWebServer.Protocols.Jwt;
using NETWebServer.Protocols.Preface;

namespace NETWebServer.Fuzz;

internal static class Targets
{
    private static readonly Http1RequestParser Parser = new(Http1Oracle.MaxHeaders);
    private static readonly Http1ResponseParser Response = new(Http1Oracle.MaxHeaders);
    private static readonly Http1ResponseParser PiecewiseResponse = new(Http1Oracle.MaxHeaders);

    private static readonly byte[] Secret = SHA256.HashData("fuzz"u8);
    private static readonly JwtKeySet SecretKeys = JwtKeySet.Parse(
        Encoding.ASCII.GetBytes($$"""{"keys":[{"kty":"oct","kid":"k","k":"{{Base64Url.EncodeToString(Secret)}}"}]}"""), out _)!;

    public static readonly Dictionary<string, Action<byte[], Random>> All = new()
    {
        ["http1-head"] = Http1Head,
        ["http1-chunked"] = Http1Chunked,
        ["http1-response"] = Http1Response,
        ["cgi-response"] = CgiResponse,
        ["fastcgi"] = FastCgi,
        ["memcached"] = Memcached,
        ["dns"] = Dns,
        ["preface"] = Preface,
        ["client-hello"] = FirstOfTls,
        ["cache-file"] = CacheFile,
        ["cache-headers"] = CacheHeaders,
        ["config"] = Config,
        ["hpack"] = Hpack,
        ["http3"] = Http3,
        ["jwt"] = Jwt,
    };

    private static void Http1Head(byte[] input, Random random)
    {
        Http1Checks.Head(input, Parser, []);
        Http1Checks.Head(input, Parser, Splits(input, random));
    }

    private static void Http1Chunked(byte[] input, Random random)
    {
        Http1Checks.Chunked(input, []);
        Http1Checks.Chunked(input, Splits(input, random));
    }

    /// <summary>The same result in pieces and at once, and never anything that could be read in two ways.</summary>
    private static void Http1Response(byte[] input, Random random) => ReadResponse(input, random, isCgi: false);

    private static void CgiResponse(byte[] input, Random random) => ReadResponse(input, random, isCgi: true);

    private static void ReadResponse(byte[] input, Random random, bool isCgi)
    {
        const int MaxHead = 4096;
        Response.Reset(isCgi);
        ParseStatus status = Response.Parse(input, MaxHead);
        PiecewiseResponse.Reset(isCgi);
        ParseStatus piecewise = ParseStatus.NeedMore;
        foreach (int split in (int[])[.. Splits(input, random), input.Length])
        {
            piecewise = piecewise == ParseStatus.NeedMore ? PiecewiseResponse.Parse(input.AsSpan(0, split), MaxHead) : piecewise;
        }

        Require(piecewise == status && PiecewiseResponse.Error == Response.Error, "pieces gave another result");
        if (status != ParseStatus.Done)
        {
            return;
        }

        Require(PiecewiseResponse.Consumed == Response.Consumed && PiecewiseResponse.ContentLength == Response.ContentLength && PiecewiseResponse.Status == Response.Status, "pieces gave another length");
        Require(input.AsSpan(0, Response.Consumed).EndsWith("\n"u8) && Response.Status is >= 100 and <= 999, "the head has no end");
        int framing = 0;
        foreach (ref readonly HeaderField field in Response.Headers)
        {
            Require(HttpSyntax.IsToken(field.Name.In(input)) && HttpSyntax.IsFieldValue(field.Value.In(input)), "a header is not valid");
            framing |= field.Known == KnownHeader.ContentLength ? 1 : field.Known == KnownHeader.TransferEncoding ? 2 : 0;
        }

        Require(framing != 3, "two lengths were accepted");
        Require(!isCgi || !Response.KeepAlive, "an application's connection would be used again");
    }

    /// <summary>The same data in pieces and at once.</summary>
    private static void FastCgi(byte[] input, Random random)
    {
        string whole = Decode(input, [input.Length]);
        Require(Decode(input, [.. Splits(input, random), input.Length]) == whole, "pieces gave another result");
    }

    private static string Decode(byte[] input, int[] ends)
    {
        var decoder = new FastCgiDecoder();
        var output = new System.Text.StringBuilder();
        var errors = new System.Text.StringBuilder();
        int start = 0;
        foreach (int end in ends)
        {
            while (true)
            {
                ReadOnlySpan<byte> rest = input.AsSpan(start, end - start);
                FastCgiStatus status = decoder.Read(rest, out int consumed, out Range data);
                Require(consumed <= rest.Length, "too much was consumed");
                start += consumed;
                if (status is FastCgiStatus.Output or FastCgiStatus.ErrorText)
                {
                    Require(consumed > 0 && !rest[data].IsEmpty, "no progress");
                    (status == FastCgiStatus.Output ? output : errors).Append(System.Text.Encoding.Latin1.GetString(rest[data]));
                    continue;
                }

                if (status != FastCgiStatus.NeedMore)
                {
                    return $"{status}|{output}|{errors}";
                }

                Require(start == end, "input was left over");
                break;
            }
        }

        return $"NeedMore|{output}|{errors}";
    }

    private static void Memcached(byte[] input, Random random)
    {
        byte[] key = MemcachedReply.MakeKey(input);
        Require(key.Length <= MemcachedReply.MaxKeyBytes && !key.AsSpan().ContainsAnyInRange((byte)0, (byte)32) && !key.Contains((byte)127), "a key is not safe");
        MemcachedStatus status = MemcachedReply.Read(input, "key"u8, out int consumed, out _, out long length);
        Require(consumed <= input.Length && length >= 0, "a length is not valid");
        Require(status != MemcachedStatus.NeedMore || input.Length < MemcachedReply.MaxLineBytes, "a line never ends");
        foreach (int split in Splits(input, random))
        {
            MemcachedStatus start = MemcachedReply.Read(input.AsSpan(0, split), "key"u8, out int used, out _, out _);
            Require(start == MemcachedStatus.NeedMore || status == MemcachedStatus.Error || (start == status && used == consumed), "a start gave another result");
        }
    }

    private static void Dns(byte[] input, Random random)
    {
        byte[] query = new byte[DnsMessage.MaxQueryBytes];
        query = query[..DnsMessage.WriteQuery(query, 0x1234, "app.example", DnsRecordType.A)];

        // With a valid start, so that the records are reached.
        byte[] message = [.. query, .. input.AsSpan(Math.Min(2, input.Length))];
        message[2] = 0x81;
        message[7] = input.Length > 0 ? input[0] : (byte)0;
        DnsAnswer answer = DnsMessage.Read(random.Next(8) == 0 ? input : message, query);
        Require(answer.Addresses.Count <= DnsMessage.MaxAddresses && answer.Addresses.All(a => a.Length == 4), "an address is not valid");
        Require(answer.Alias is null || DnsMessage.IsValidName(answer.Alias), "an alias is not valid");
    }

    private static void Preface(byte[] input, Random random)
    {
        ProxyHeaderStatus status = ProxyHeader.Parse(input, out int consumed, out _, out _);
        Require(consumed <= input.Length && consumed <= ProxyHeader.MaxBytes, "too much was consumed");
        Require(status != ProxyHeaderStatus.NeedMore || input.Length < ProxyHeader.MaxBytes, "a header never ends");
        foreach (int split in Splits(input, random))
        {
            ProxyHeaderStatus start = ProxyHeader.Parse(input.AsSpan(0, split), out int used, out _, out _);
            Require(start == ProxyHeaderStatus.NeedMore || (start == status && used == consumed), "a start gave another result");
        }
    }

    private static void FirstOfTls(byte[] input, Random random)
    {
        ClientHelloStatus status = ClientHello.Parse(input, out ClientHello hello);
        string name = Encoding.ASCII.GetString(hello.ServerName);
        Require(name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_'), "a name has other characters");
        Require(status != ClientHelloStatus.NeedMore || input.Length < ClientHello.MaxBytes, "a message never ends");
        for (ReadOnlySpan<byte> rest = hello.Protocols; !rest.IsEmpty; rest = rest[(rest[0] + 1)..])
        {
            Require(rest[0] > 0 && rest[0] < rest.Length, "a protocol has no name");
        }

        foreach (int split in Splits(input, random))
        {
            ClientHelloStatus start = ClientHello.Parse(input.AsSpan(0, split), out ClientHello first);
            Require(start == ClientHelloStatus.NeedMore || (start == status && first.ServerName.SequenceEqual(hello.ServerName)), "a start gave another result");
        }
    }

    private static void Require(bool condition, string problem)
    {
        if (!condition)
        {
            throw new InvalidOperationException(problem);
        }
    }

    private static void Config(byte[] input, Random random)
    {
        ConfigFile file;
        try
        {
            file = ConfigParser.Parse("fuzz", input);
        }
        catch (ConfigException e) when (e.Problem.Location is { Line: > 0, Column: > 0 })
        {
            return;
        }

        if (!file.ToBytes().AsSpan().SequenceEqual(input))
        {
            throw new InvalidOperationException("writing back changed the file");
        }

        // An edit must keep every other directive as it was.
        var editor = new ConfigEditor(file);
        int before = Count(file.Directives);
        List<ConfigDirective> blocks = [.. file.Directives.Where(d => d.Block is not null)];
        ConfigDirective? block = blocks.Count > 0 ? blocks[random.Next(blocks.Count)] : null;
        editor.Add(block, "added", "x; y { } # \" ' \\");
        if (Count(editor.File.Directives) != before + 1)
        {
            throw new InvalidOperationException("adding one directive changed others");
        }
    }

    /// <summary>The start of a file in the cache folder, as it is and with checksums that fit.</summary>
    private static void CacheFile(byte[] input, Random random)
    {
        StoredResponse.Read(input, out _);
        if (input.Length < StoredResponse.FixedBytes)
        {
            return;
        }

        byte[] head = [.. input];
        "NWSCAC01"u8.CopyTo(head);
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(StoredResponse.FreshnessBytes), head.Length);
        StoredResponse.WriteSums(head);
        if (StoredResponse.Read(head, out Freshness? freshness) is not { } response)
        {
            return;
        }

        byte[] again = response.Write(freshness!);
        StoredResponse? second = StoredResponse.Read(again, out Freshness? secondFreshness);
        Require(second is not null && secondFreshness == freshness && second.Status == response.Status && second.Key.Span.SequenceEqual(response.Key.Span)
            && second.Headers.Span.SequenceEqual(response.Headers.Span) && second.BodyLength == response.BodyLength, "writing back changed the file");

        again[random.Next(again.Length)] ^= (byte)(1 << random.Next(8));
        Require(StoredResponse.Read(again, out _) is null, "a changed file was accepted");
    }

    /// <summary>One header on each line. The first byte chooses what is ignored and whether there was a password.</summary>
    private static void CacheHeaders(byte[] input, Random random)
    {
        const long Now = 1_800_000_000;
        if (input.Length == 0)
        {
            return;
        }

        bool hadPassword = (input[0] & 1) != 0;
        long? configured = (input[0] & 2) != 0 ? 60 : null;
        var rules = new CacheRules(Now);
        bool forbids = false, isForProxy = false, isShared = false;
        foreach (string line in Encoding.Latin1.GetString(input.AsSpan(1)).Split('\n'))
        {
            string[] parts = line.Split(':', 2);
            if (parts.Length < 2)
            {
                continue;
            }

            rules.Read(Encoding.Latin1.GetBytes(parts[0]), Encoding.Latin1.GetBytes(parts[1]), IgnoredHeaders.None);
            string name = parts[0].ToUpperInvariant();
            string value = parts[1].ToUpperInvariant().Replace('\t', ' ').Trim(' ');
            Require(name != "SET-COOKIE" || rules.Decide(200, configured, hadPassword) is null, "a cookie was stored");
            isForProxy |= name == "X-ACCEL-EXPIRES";
            forbids |= name == "CACHE-CONTROL" && value is "NO-STORE" or "NO-CACHE" or "PRIVATE";
            isShared |= name == "CACHE-CONTROL" && (value.Contains("PUBLIC", StringComparison.Ordinal) || value.Contains("S-MAXAGE", StringComparison.Ordinal));
        }

        if (rules.Decide(200, configured, hadPassword) is not { } freshness)
        {
            return;
        }

        Require(!forbids || isForProxy, "a response was stored against its own words");
        Require(!hadPassword || isShared, "the answer to a password was stored for others");
        Require(freshness.Until > Now && freshness.Until <= Now + int.MaxValue && freshness.Since <= Now, "impossible times");
        Require(freshness is { WhileRevalidating: >= 0, IfError: >= 0 }, "negative times");
        Require(rules.Vary is null || (rules.Vary != "*" && rules.Vary.Split(',').All(n => HttpSyntax.IsToken(Encoding.ASCII.GetBytes(n)))), "variants that nobody can tell apart");
    }

    /// <summary>Several header blocks for one connection. What was decoded must survive being encoded again.</summary>
    private static void Hpack(byte[] input, Random random)
    {
        var decoder = new HpackDecoder();
        var second = new HpackDecoder();
        while (input.Length > 0)
        {
            // The first byte is the length of a block, so that blocks can build on each other.
            int length = Math.Min(input[0], input.Length - 1);
            var headers = new HeaderList();
            if (!decoder.TryDecode(input.AsSpan(1, length), ref headers))
            {
                return;
            }

            var writer = new ByteWriter(new byte[headers.Bytes * 2 + headers.All.Count * 16]);
            foreach ((string name, string value) in headers.All)
            {
                HpackEncoder.Write(ref writer, Encoding.Latin1.GetBytes(name), Encoding.Latin1.GetBytes(value), isSecret: random.Next(2) == 0);
            }

            var again = new HeaderList();
            Require(!writer.Truncated && second.TryDecode(writer.Written, ref again), "our own block cannot be read");
            Require(again.All.SequenceEqual(headers.All.Select(h => (h.Name.ToLowerInvariant(), h.Value))), "a header has changed");
            input = input[(1 + length)..];
        }
    }

    /// <summary>The first byte says what the rest is: a header block (H), settings (S), frames (F) or what a client says about tables (T).</summary>
    private static void Http3(byte[] input, Random random)
    {
        if (input.Length == 0)
        {
            return;
        }

        ReadOnlySpan<byte> rest = input.AsSpan(1);
        Span<byte> written = stackalloc byte[Http3FrameHeader.MaxSize];
        switch (input[0])
        {
            case (byte)'H':
                var headers = new HeaderList();
                if (QpackDecoder.TryDecode(rest, ref headers))
                {
                    var writer = new ByteWriter(new byte[headers.Bytes * 2 + headers.All.Count * 16 + 2]);
                    QpackEncoder.Begin(ref writer);
                    foreach ((string name, string value) in headers.All)
                    {
                        QpackEncoder.Write(ref writer, Encoding.Latin1.GetBytes(name), Encoding.Latin1.GetBytes(value), isSecret: random.Next(2) == 0);
                    }

                    var again = new HeaderList();
                    Require(!writer.Truncated && QpackDecoder.TryDecode(writer.Written, ref again), "our own block cannot be read");
                    Require(again.All.SequenceEqual(headers.All.Select(h => (h.Name.ToLowerInvariant(), h.Value))), "a header has changed");
                }

                break;

            case (byte)'S':
                _ = Http3Settings.IsValid(rest);
                break;

            case (byte)'F':
                while (Http3FrameHeader.Read(rest, out Http3FrameHeader frame) is > 0 and int size)
                {
                    Require(frame.Length >= 0 && size <= Http3FrameHeader.MaxSize, "a frame has an impossible size");
                    Require(size == 1 || Http3FrameHeader.Read(rest[..(size - 1)], out _) == 0, "a part of a frame header was read as a whole one");
                    int length = frame.Write(written);
                    Require(Http3FrameHeader.Read(written[..length], out Http3FrameHeader same) == length && same == frame, "a frame header has changed");
                    rest = rest[size..];
                }

                break;

            case (byte)'T':
                // The same answer at once and in pieces.
                var whole = new QpackStreams();
                var pieces = new QpackStreams();
                int cut = random.Next(rest.Length + 1);
                Require(whole.IsValidForDecoder(rest) == (pieces.IsValidForDecoder(rest[..cut]) && pieces.IsValidForDecoder(rest[cut..])), "a part gives another result");
                break;
        }
    }

    /// <summary>The first byte says what the rest is: a token (T), a key set (K), or header and claims that get a real signature (S).</summary>
    private static void Jwt(byte[] input, Random random)
    {
        if (input.Length == 0)
        {
            return;
        }

        ReadOnlySpan<byte> rest = input.AsSpan(1);
        if (input[0] == 'K')
        {
            JwtKeySet? set = JwtKeySet.Parse(rest.ToArray(), out string? problem);
            Require(set is not null || problem is not null, "a key set was refused without a reason");
            return;
        }

        byte[] text = rest.ToArray();
        if (input[0] == 'S')
        {
            int line = rest.IndexOf((byte)'\n');
            string signed = $"{Base64Url.EncodeToString(rest[..Math.Max(line, 0)])}.{Base64Url.EncodeToString(rest[(line + 1)..])}";
            byte[] signature = HMACSHA256.HashData(Secret, Encoding.ASCII.GetBytes(signed));
            text = Encoding.ASCII.GetBytes($"{signed}.{Base64Url.EncodeToString(signature)}");
        }

        if (JwtToken.Parse(text, out string? reason) is not { } token)
        {
            Require(reason is not null, "a token was refused without a reason");
            return;
        }

        bool isValid = token.CheckSignature(SecretKeys, JwtAlgorithms.HS256 | JwtAlgorithms.PublicKey) == JwtSignature.Valid;
        Require(isValid == (input[0] == 'S' && token.AlgorithmName == "HS256" && token.KeyId is null or "k"), "the signature got the wrong answer");
        Require(token.CheckSignature(SecretKeys, JwtAlgorithms.PublicKey) != JwtSignature.Valid, "an algorithm was used that is not allowed");
        bool isGood = token.CheckClaims(new JwtRules { Leeway = TimeSpan.FromSeconds(60) }, DateTimeOffset.FromUnixTimeSeconds(1_800_000_000)) is null;
        var writer = new ByteWriter(new byte[64]);
        bool hasEnd = token.WriteClaim(["exp"], ref writer);
        Require(!isGood || hasEnd, "a token without an end is good");
        Require(!isGood || token.CheckClaims(new JwtRules(), DateTimeOffset.FromUnixTimeSeconds(253402300799)) is not null, "a token never ends");

        // Too little room must only cut the value.
        writer = new ByteWriter(new byte[random.Next(20)]);
        token.WriteHeader(["alg"], ref writer);
        token.WriteClaim(["a", "b"], ref writer);
        token.WriteClaim(["a"], ref writer);
    }

    private sealed class HeaderList : IHeaderSink
    {
        public List<(string Name, string Value)> All { get; } = [];

        public int Bytes { get; private set; }

        public void OnHeader(scoped ReadOnlySpan<byte> name, scoped ReadOnlySpan<byte> value)
        {
            if (!HttpSyntax.IsToken(name.StartsWith(":"u8) ? name[1..] : name))
            {
                // The connection refuses such a request before anything is written again.
                return;
            }

            All.Add((Encoding.Latin1.GetString(name), Encoding.Latin1.GetString(value)));
            Bytes += name.Length + value.Length;
        }
    }

    private static int Count(IReadOnlyList<ConfigDirective> directives) =>
        directives.Sum(d => 1 + (d.Block is null ? 0 : Count(d.Block)));

    private static int[] Splits(byte[] input, Random random)
    {
        int[] splits = new int[random.Next(1, 6)];
        for (int i = 0; i < splits.Length; i++)
        {
            splits[i] = random.Next(input.Length + 1);
        }

        Array.Sort(splits);
        return splits;
    }
}
