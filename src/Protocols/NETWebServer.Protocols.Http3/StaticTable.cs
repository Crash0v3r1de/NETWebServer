namespace NETWebServer.Protocols.Http3;

/// <summary>The fixed table of RFC 9204, appendix A. Its first entry has the number 0.</summary>
internal static class StaticTable
{
    public const int Count = 99;

    private static readonly (byte[] Name, byte[] Value)[] Entries =
    [
        E(":authority"), E(":path", "/"), E("age", "0"),
        E("content-disposition"), E("content-length", "0"), E("cookie"),
        E("date"), E("etag"), E("if-modified-since"),
        E("if-none-match"), E("last-modified"), E("link"),
        E("location"), E("referer"), E("set-cookie"),
        E(":method", "CONNECT"), E(":method", "DELETE"), E(":method", "GET"),
        E(":method", "HEAD"), E(":method", "OPTIONS"), E(":method", "POST"),
        E(":method", "PUT"), E(":scheme", "http"), E(":scheme", "https"),
        E(":status", "103"), E(":status", "200"), E(":status", "304"),
        E(":status", "404"), E(":status", "503"), E("accept", "*/*"),
        E("accept", "application/dns-message"), E("accept-encoding", "gzip, deflate, br"), E("accept-ranges", "bytes"),
        E("access-control-allow-headers", "cache-control"), E("access-control-allow-headers", "content-type"), E("access-control-allow-origin", "*"),
        E("cache-control", "max-age=0"), E("cache-control", "max-age=2592000"), E("cache-control", "max-age=604800"),
        E("cache-control", "no-cache"), E("cache-control", "no-store"), E("cache-control", "public, max-age=31536000"),
        E("content-encoding", "br"), E("content-encoding", "gzip"), E("content-type", "application/dns-message"),
        E("content-type", "application/javascript"), E("content-type", "application/json"), E("content-type", "application/x-www-form-urlencoded"),
        E("content-type", "image/gif"), E("content-type", "image/jpeg"), E("content-type", "image/png"),
        E("content-type", "text/css"), E("content-type", "text/html; charset=utf-8"), E("content-type", "text/plain"),
        E("content-type", "text/plain;charset=utf-8"), E("range", "bytes=0-"), E("strict-transport-security", "max-age=31536000"),
        E("strict-transport-security", "max-age=31536000; includesubdomains"), E("strict-transport-security", "max-age=31536000; includesubdomains; preload"), E("vary", "accept-encoding"),
        E("vary", "origin"), E("x-content-type-options", "nosniff"), E("x-xss-protection", "1; mode=block"),
        E(":status", "100"), E(":status", "204"), E(":status", "206"),
        E(":status", "302"), E(":status", "400"), E(":status", "403"),
        E(":status", "421"), E(":status", "425"), E(":status", "500"),
        E("accept-language"), E("access-control-allow-credentials", "FALSE"), E("access-control-allow-credentials", "TRUE"),
        E("access-control-allow-headers", "*"), E("access-control-allow-methods", "get"), E("access-control-allow-methods", "get, post, options"),
        E("access-control-allow-methods", "options"), E("access-control-expose-headers", "content-length"), E("access-control-request-headers", "content-type"),
        E("access-control-request-method", "get"), E("access-control-request-method", "post"), E("alt-svc", "clear"),
        E("authorization"), E("content-security-policy", "script-src 'none'; object-src 'none'; base-uri 'none'"), E("early-data", "1"),
        E("expect-ct"), E("forwarded"), E("if-range"),
        E("origin"), E("purpose", "prefetch"), E("server"),
        E("timing-allow-origin", "*"), E("upgrade-insecure-requests", "1"), E("user-agent"),
        E("x-forwarded-for"), E("x-frame-options", "deny"), E("x-frame-options", "sameorigin"),
    ];

    // The numbers of the entries by the length of their name, so that only a few are compared.
    private static readonly byte[][] ByLength =
    [
        .. Enumerable.Range(0, Entries.Max(e => e.Name.Length) + 1)
            .Select(length => Enumerable.Range(0, Count).Where(i => Entries[i].Name.Length == length).Select(i => (byte)i).ToArray()),
    ];

    public static ReadOnlySpan<byte> Name(int index) => Entries[index].Name;

    public static ReadOnlySpan<byte> Value(int index) => Entries[index].Value;

    /// <summary>Finds the entry with this name and value, or else the first one with this name, whatever its case, or -1.</summary>
    public static int Find(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value, out bool isExact)
    {
        isExact = false;
        int found = -1;
        if (name.Length < ByLength.Length)
        {
            foreach (byte index in ByLength[name.Length])
            {
                if (System.Text.Ascii.EqualsIgnoreCase(Entries[index].Name, name))
                {
                    if (value.SequenceEqual(Entries[index].Value))
                    {
                        isExact = true;
                        return index;
                    }

                    found = found < 0 ? index : found;
                }
            }
        }

        return found;
    }

    private static (byte[] Name, byte[] Value) E(string name, string value = "") =>
        (System.Text.Encoding.ASCII.GetBytes(name), System.Text.Encoding.ASCII.GetBytes(value));
}
