using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace NETWebServer.Bench.Runner.Remote;

/// <summary>
/// The conversation between the two machines. Both sides prove that they know the code without
/// sending it, and every message carries an HMAC-SHA256 over its direction, its number and its
/// text, so it cannot be changed, repeated or sent back. Messages are not encrypted: they hold only
/// measurements.
/// </summary>
internal sealed class ControlChannel : IDisposable
{
    /// <summary>The largest message. Anything longer ends the connection before it is read.</summary>
    public const int MaxMessage = 64 * 1024;

    private const int NonceSize = 32;
    private const int MacSize = HMACSHA256.HashSizeInBytes;

    private static readonly TimeSpan HandshakeLimit = TimeSpan.FromSeconds(10);

    private readonly Stream _stream;
    private readonly byte[] _key;
    private readonly bool _isServer;
    private long _sent;
    private long _received;

    private ControlChannel(Stream stream, byte[] key, bool isServer)
    {
        _stream = stream;
        _key = key;
        _isServer = isServer;
    }

    /// <exception cref="ControlException">The other side does not know the code.</exception>
    public static async Task<ControlChannel> AcceptAsync(Stream stream, byte[] code, CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(HandshakeLimit);
        byte[] serverNonce = RandomNumberGenerator.GetBytes(NonceSize);
        await stream.WriteAsync(serverNonce, limit.Token);

        byte[] answer = new byte[NonceSize + MacSize];
        await stream.ReadExactlyAsync(answer, limit.Token);
        byte[] nonces = [.. serverNonce, .. answer.AsSpan(0, NonceSize)];
        if (!CryptographicOperations.FixedTimeEquals(answer.AsSpan(NonceSize), Proof(code, "load"u8, nonces)))
        {
            throw new ControlException("wrong code");
        }

        await stream.WriteAsync(Proof(code, "server"u8, nonces), limit.Token);
        return new ControlChannel(stream, Proof(code, "session"u8, nonces), isServer: true);
    }

    /// <exception cref="ControlException">The other side does not know the code.</exception>
    public static async Task<ControlChannel> ConnectAsync(Stream stream, byte[] code, CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(HandshakeLimit);
        byte[] serverNonce = new byte[NonceSize];
        await stream.ReadExactlyAsync(serverNonce, limit.Token);
        byte[] clientNonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] nonces = [.. serverNonce, .. clientNonce];
        await stream.WriteAsync((byte[])[.. clientNonce, .. Proof(code, "load"u8, nonces)], limit.Token);

        byte[] proof = new byte[MacSize];
        try
        {
            await stream.ReadExactlyAsync(proof, limit.Token);
        }
        catch (EndOfStreamException)
        {
            throw new ControlException("the server did not accept the code");
        }

        return CryptographicOperations.FixedTimeEquals(proof, Proof(code, "server"u8, nonces))
            ? new ControlChannel(stream, Proof(code, "session"u8, nonces), isServer: false)
            : throw new ControlException("the other side does not know the code, so it is not the server role");
    }

    public async Task SendAsync<T>(T message, JsonTypeInfo<T> type, CancellationToken stop)
    {
        byte[] text = JsonSerializer.SerializeToUtf8Bytes(message, type);
        if (text.Length > MaxMessage)
        {
            throw new ControlException("the message is too large to send");
        }

        byte[] frame = new byte[4 + text.Length + MacSize];
        BinaryPrimitives.WriteInt32BigEndian(frame, text.Length);
        text.CopyTo(frame, 4);
        Mac(text, _sent++, fromServer: _isServer).CopyTo(frame, 4 + text.Length);
        await _stream.WriteAsync(frame, stop);
        await _stream.FlushAsync(stop);
    }

    /// <summary>The next message, or null when the other side has closed the connection.</summary>
    public async Task<T?> ReceiveAsync<T>(JsonTypeInfo<T> type, CancellationToken stop)
        where T : class
    {
        byte[] header = new byte[4];
        if (await _stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, stop) < header.Length)
        {
            return null;
        }

        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is < 0 or > MaxMessage)
        {
            throw new ControlException("the message is too large");
        }

        byte[] body = new byte[length + MacSize];
        await _stream.ReadExactlyAsync(body, stop);
        if (!CryptographicOperations.FixedTimeEquals(body.AsSpan(length), Mac(body.AsSpan(0, length), _received++, fromServer: !_isServer)))
        {
            throw new ControlException("the message is not authentic");
        }

        try
        {
            return JsonSerializer.Deserialize(body.AsSpan(0, length), type);
        }
        catch (JsonException)
        {
            throw new ControlException("the message cannot be read");
        }
    }

    public void Dispose()
    {
        _stream.Dispose();
        CryptographicOperations.ZeroMemory(_key);
    }

    private byte[] Mac(ReadOnlySpan<byte> text, long number, bool fromServer)
    {
        Span<byte> prefix = stackalloc byte[9];
        prefix[0] = fromServer ? (byte)'S' : (byte)'L';
        BinaryPrimitives.WriteInt64BigEndian(prefix[1..], number);
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, _key);
        hmac.AppendData(prefix);
        hmac.AppendData(text);
        return hmac.GetHashAndReset();
    }

    private static byte[] Proof(byte[] code, ReadOnlySpan<byte> purpose, byte[] nonces) =>
        HMACSHA256.HashData(code, (byte[])[.. "nws-bench-1 "u8, .. purpose, .. nonces]);
}

internal sealed class ControlException(string message) : Exception(message);
