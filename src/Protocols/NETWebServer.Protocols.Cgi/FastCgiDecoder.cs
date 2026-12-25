namespace NETWebServer.Protocols.Cgi;

public enum FastCgiRecord : byte
{
    BeginRequest = 1,
    EndRequest = 3,
    Parameters = 4,
    Input = 5,
    Output = 6,
    ErrorText = 7,
}

public enum FastCgiStatus
{
    /// <summary>All input was used.</summary>
    NeedMore,

    /// <summary>Part of the response.</summary>
    Output,

    /// <summary>Something for the error log.</summary>
    ErrorText,

    /// <summary>The application has finished the request.</summary>
    Done,

    /// <summary>The application has no room for the request.</summary>
    Refused,

    /// <summary>The bytes are not FastCGI.</summary>
    Error,
}

/// <summary>Takes the records of an answer apart. A record may arrive in any number of pieces.</summary>
public struct FastCgiDecoder
{
    private ulong _header;
    private int _headerBytes;
    private FastCgiRecord _type;
    private int _content;
    private int _padding;
    private int _endBytes;
    private byte _protocolStatus;

    /// <param name="input">The bytes that were not used yet.</param>
    /// <param name="consumed">How many of them were used now.</param>
    /// <param name="data">For <see cref="FastCgiStatus.Output"/> and <see cref="FastCgiStatus.ErrorText"/>: where the data is.</param>
    public FastCgiStatus Read(ReadOnlySpan<byte> input, out int consumed, out Range data)
    {
        consumed = 0;
        data = default;
        while (true)
        {
            if (_content > 0)
            {
                int count = Math.Min(_content, input.Length - consumed);
                if (count == 0)
                {
                    return FastCgiStatus.NeedMore;
                }

                int start = consumed;
                consumed += count;
                _content -= count;
                if (_type != FastCgiRecord.EndRequest)
                {
                    data = start..consumed;
                    return _type == FastCgiRecord.Output ? FastCgiStatus.Output : FastCgiStatus.ErrorText;
                }

                foreach (byte b in input[start..consumed])
                {
                    _protocolStatus = _endBytes++ == 4 ? b : _protocolStatus;
                }

                if (_content == 0)
                {
                    return _protocolStatus == 0 ? FastCgiStatus.Done : FastCgiStatus.Refused;
                }

                continue;
            }

            int skipped = Math.Min(_padding, input.Length - consumed);
            _padding -= skipped;
            consumed += skipped;
            if (consumed == input.Length)
            {
                return FastCgiStatus.NeedMore;
            }

            _header = (_header << 8) | input[consumed++];
            if (++_headerBytes < CgiEncoder.RecordHeaderBytes)
            {
                continue;
            }

            _headerBytes = 0;
            _type = (FastCgiRecord)(byte)(_header >> 48);
            _content = (ushort)(_header >> 16);
            _padding = (byte)(_header >> 8);
            bool isValid = (byte)(_header >> 56) == 1 && (ushort)(_header >> 32) == 1
                && (_type is FastCgiRecord.Output or FastCgiRecord.ErrorText || (_type == FastCgiRecord.EndRequest && _content == 8));
            if (!isValid)
            {
                return FastCgiStatus.Error;
            }
        }
    }
}
