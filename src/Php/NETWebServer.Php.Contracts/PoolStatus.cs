using System.Globalization;
using System.Text;

namespace NETWebServer.Php.Contracts;

/// <summary>What the web server may ask of a pool, as one byte.</summary>
public static class PoolRequest
{
    /// <summary>Answered with a <see cref="PoolStatus"/>.</summary>
    public const byte Status = (byte)'S';

    /// <summary>Read the pool's file again and replace the workers if it has changed. Answered in the same way.</summary>
    public const byte Reload = (byte)'R';
}

/// <summary>The state of a pool, sent as one line of numbers.</summary>
/// <param name="Workers">How many workers there should be.</param>
/// <param name="Running">How many there are.</param>
/// <param name="Started">Workers started since the pool started.</param>
/// <param name="Crashes">Workers that ended by themselves with an error.</param>
/// <param name="Memory">Memory of all workers, in bytes.</param>
public readonly record struct PoolStatus(int Workers, int Running, long Started, long Crashes, long Memory)
{
    /// <summary>No message is longer.</summary>
    public const int MaxBytes = 128;

    private const string Version = "1";

    public byte[] ToBytes() =>
        Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{Version} {Workers} {Running} {Started} {Crashes} {Memory}\n"));

    /// <summary>Reads a message. The sender runs scripts of others, so nothing but the exact form is accepted.</summary>
    public static bool TryParse(ReadOnlySpan<byte> message, out PoolStatus status)
    {
        status = default;
        if (message.Length > MaxBytes || message.IsEmpty || message[^1] != '\n')
        {
            return false;
        }

        Span<long> numbers = stackalloc long[6];
        int count = 0;
        foreach (Range part in message[..^1].Split((byte)' '))
        {
            if (count == numbers.Length
                || !long.TryParse(message[part], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[count++]))
            {
                return false;
            }
        }

        if (count != numbers.Length || numbers[0] != 1 || numbers[1] > int.MaxValue || numbers[2] > int.MaxValue)
        {
            return false;
        }

        status = new PoolStatus((int)numbers[1], (int)numbers[2], numbers[3], numbers[4], numbers[5]);
        return true;
    }
}
