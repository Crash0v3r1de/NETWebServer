using System.Security.Cryptography;

namespace NETWebServer.Http.Gateway;

/// <summary>
/// Checks passwords for the whole process. Slow hashes would otherwise be an easy way to use up
/// all processors: only a few are worked out at a time, and a password that was right is
/// remembered for some minutes, so that a client pays once and not for every request.
/// </summary>
internal sealed class PasswordGate : IDisposable
{
    private const int MaxWaiting = 100;
    private const int MaxRemembered = 10_000;
    private const long RememberMs = 5 * 60 * 1000;

    // Only this process can work out the names of remembered passwords.
    private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);
    private readonly SemaphoreSlim _slots = new(Math.Max(1, Environment.ProcessorCount / 2));
    private readonly Dictionary<UInt128, long> _remembered = [];
    private readonly Lock _lock = new();
    private int _waiting;

    /// <summary>Checks a password. Null means that too many others are waiting.</summary>
    /// <param name="hash">What is stored for the user, or any other hash if there is no such user.</param>
    /// <param name="password">What the client sent.</param>
    /// <param name="exists">Whether the user exists. If not, the check takes as long and fails.</param>
    public async ValueTask<bool?> CheckAsync(PasswordHash hash, byte[] password, bool exists)
    {
        UInt128 name = NameOf(hash, password);
        long now = Environment.TickCount64;
        lock (_lock)
        {
            if (exists && _remembered.TryGetValue(name, out long until) && now < until)
            {
                return true;
            }
        }

        if (Interlocked.Increment(ref _waiting) > MaxWaiting)
        {
            Interlocked.Decrement(ref _waiting);
            return null;
        }

        bool valid;
        try
        {
            await _slots.WaitAsync().ConfigureAwait(false);
            try
            {
                valid = await Task.Run(() => hash.Verify(password)).ConfigureAwait(false) && exists;
            }
            finally
            {
                _slots.Release();
            }
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }

        if (valid)
        {
            lock (_lock)
            {
                if (_remembered.Count >= MaxRemembered)
                {
                    _remembered.Clear();
                }

                _remembered[name] = now + RememberMs;
            }
        }

        return valid;
    }

    public void Dispose() => _slots.Dispose();

    private UInt128 NameOf(PasswordHash hash, byte[] password)
    {
        // The stored form has no zero byte, so the two parts cannot be moved against each other.
        byte[] input = [.. System.Text.Encoding.UTF8.GetBytes(hash.Text), 0, .. password];
        Span<byte> result = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(_secret, input, result);
        return BitConverter.ToUInt128(result);
    }
}
