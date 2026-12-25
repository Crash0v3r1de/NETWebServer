namespace NETWebServer.Protocols.Http3;

/// <summary>Checks the two streams on which a client talks about tables. With tables of size zero there is almost nothing to say.</summary>
public struct QpackStreams
{
    private bool _inNumber;
    private int _numberBytes;

    /// <summary>The only instruction for a table without room is to give it the size zero.</summary>
    public static bool IsValidForEncoder(ReadOnlySpan<byte> input) => !input.ContainsAnyExcept((byte)0x20);

    /// <summary>
    /// Clients may say that they stopped reading a stream. Everything else is about a table that the
    /// server never used. Call it with the parts of the stream in their order.
    /// </summary>
    public bool IsValidForDecoder(ReadOnlySpan<byte> input)
    {
        foreach (byte next in input)
        {
            if (_inNumber)
            {
                // A stream number has at most 62 bits.
                _inNumber = next >= 0x80;
                if (++_numberBytes > 9)
                {
                    return false;
                }
            }
            else if (next is >= 0x40 and < 0x80)
            {
                _inNumber = next == 0x7F;
                _numberBytes = 0;
            }
            else
            {
                return false;
            }
        }

        return true;
    }
}
