using NETWebServer.Configuration;
using NETWebServer.Protocols.Cgi;
using NETWebServer.Protocols.Dns;
using NETWebServer.Protocols.Http1;
using NETWebServer.Protocols.Preface;

namespace NETWebServer.Fuzz;

internal static class Targets
{
    private static readonly Http1RequestParser Parser = new(Http1Oracle.MaxHeaders);
    private static readonly Http1ResponseParser Response = new(Http1Oracle.MaxHeaders);
    private static readonly Http1ResponseParser PiecewiseResponse = new(Http1Oracle.MaxHeaders);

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
        ["config"] = Config,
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
