namespace NETWebServer.Protocols.Http2;

/// <summary>The fixed table of RFC 7541, appendix A. Its first entry has the number 1.</summary>
internal static class StaticTable
{
    public const int Count = 61;

    private static readonly (byte[] Name, byte[] Value)[] Entries =
    [
        E(":authority"), E(":method", "GET"), E(":method", "POST"), E(":path", "/"), E(":path", "/index.html"),
        E(":scheme", "http"), E(":scheme", "https"), E(":status", "200"), E(":status", "204"), E(":status", "206"),
        E(":status", "304"), E(":status", "400"), E(":status", "404"), E(":status", "500"), E("accept-charset"),
        E("accept-encoding", "gzip, deflate"), E("accept-language"), E("accept-ranges"), E("accept"), E("access-control-allow-origin"),
        E("age"), E("allow"), E("authorization"), E("cache-control"), E("content-disposition"),
        E("content-encoding"), E("content-language"), E("content-length"), E("content-location"), E("content-range"),
        E("content-type"), E("cookie"), E("date"), E("etag"), E("expect"),
        E("expires"), E("from"), E("host"), E("if-match"), E("if-modified-since"),
        E("if-none-match"), E("if-range"), E("if-unmodified-since"), E("last-modified"), E("link"),
        E("location"), E("max-forwards"), E("proxy-authenticate"), E("proxy-authorization"), E("range"),
        E("referer"), E("refresh"), E("retry-after"), E("server"), E("set-cookie"),
        E("strict-transport-security"), E("transfer-encoding"), E("user-agent"), E("vary"), E("via"),
        E("www-authenticate"),
    ];

    // The numbers of the entries by the length of their name, so that only a few are compared.
    private static readonly byte[][] ByLength =
    [
        .. Enumerable.Range(0, Entries.Max(e => e.Name.Length) + 1)
            .Select(length => Enumerable.Range(1, Count).Where(i => Entries[i - 1].Name.Length == length).Select(i => (byte)i).ToArray()),
    ];

    public static ReadOnlySpan<byte> Name(int index) => Entries[index - 1].Name;

    public static ReadOnlySpan<byte> Value(int index) => Entries[index - 1].Value;

    /// <summary>The first entry with this name, whatever its case, or zero.</summary>
    public static int Find(ReadOnlySpan<byte> name)
    {
        if (name.Length < ByLength.Length)
        {
            foreach (byte index in ByLength[name.Length])
            {
                if (System.Text.Ascii.EqualsIgnoreCase(Entries[index - 1].Name, name))
                {
                    return index;
                }
            }
        }

        return 0;
    }

    private static (byte[] Name, byte[] Value) E(string name, string value = "") =>
        (System.Text.Encoding.ASCII.GetBytes(name), System.Text.Encoding.ASCII.GetBytes(value));
}
