using System.Text;

namespace NETWebServer.Bench.Common;

/// <summary>What every subject answers. The table is in <c>bench/README.md</c>.</summary>
public static class Endpoints
{
    public const string ContentType = "text/plain";

    /// <summary>
    /// Bodies larger than this are written in slices of this size, waiting for each one, so that no
    /// subject copies 10 MB into its own memory because of how the handler was written.
    /// </summary>
    public const int WriteSlice = 64 * 1024;

    private static readonly byte[] Hello = "Hello, World!"u8.ToArray();
    private static readonly byte[] Size1K = Text(1 << 10);
    private static readonly byte[] Size100K = Text(100 << 10);
    private static readonly byte[] Size10M = Text(10 << 20);

    /// <summary>The body for a GET, or null when the answer is 404.</summary>
    public static byte[]? Find(string path) => path switch
    {
        "/" => Hello,
        "/1k" => Size1K,
        "/100k" => Size100K,
        "/10m" => Size10M,
        _ => null,
    };

    /// <summary>The same for an engine that keeps the path as bytes.</summary>
    public static byte[]? Find(ReadOnlySpan<byte> path)
    {
        if (path.SequenceEqual("/"u8))
        {
            return Hello;
        }

        return path.SequenceEqual("/1k"u8) ? Size1K
            : path.SequenceEqual("/100k"u8) ? Size100K
            : path.SequenceEqual("/10m"u8) ? Size10M
            : null;
    }

    private static byte[] Text(int length)
    {
        byte[] line = Encoding.ASCII.GetBytes("The quick brown fox jumps over the lazy dog, 0123456789 times.\n");
        byte[] body = new byte[length];
        for (int i = 0; i < length; i++)
        {
            body[i] = line[i % line.Length];
        }

        return body;
    }
}
