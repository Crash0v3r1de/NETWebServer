using System.Security.Cryptography;

namespace NETWebServer.Upstream;

/// <summary>
/// What a group knows about one request while it chooses servers for it. It is used again for
/// other requests after <see cref="Reset"/>.
/// </summary>
public sealed class Choice
{
    private readonly List<Peer> _tried = [];

    /// <summary>Servers that were chosen for this request, the last one at the end.</summary>
    public IReadOnlyList<Peer> Tried => _tried;

    /// <summary>What decides about the server for the hash methods: a key, or the client's address.</summary>
    public ReadOnlyMemory<byte> Key { get; set; }

    /// <summary>The <see cref="Peer.Token"/> that the client has sent. It may be anything.</summary>
    public ReadOnlyMemory<byte> Token { get; set; }

    /// <summary>Where the search with <see cref="Key"/> is, so that a retry goes on from there.</summary>
    internal uint Hash { get; set; }

    internal int Searches { get; set; }

    /// <summary>How many numbers were made from the key.</summary>
    internal int Hashes { get; set; }

    /// <summary>Whether the last server was chosen to see if it works again.</summary>
    internal bool IsTrial { get; set; }

    public void Reset()
    {
        _tried.Clear();
        Key = default;
        Token = default;
        Hash = 0;
        Searches = 0;
        Hashes = 0;
        IsTrial = false;
    }

    /// <summary>Whether the client's token is that of a server.</summary>
    public bool BelongsTo(Peer peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        return !Token.IsEmpty && CryptographicOperations.FixedTimeEquals(Token.Span, peer.Token.Span);
    }

    internal void Add(Peer peer) => _tried.Add(peer);

    internal bool HasTried(Peer peer)
    {
        foreach (Peer tried in _tried)
        {
            if (ReferenceEquals(tried, peer))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>How a request to a server ended.</summary>
/// <param name="IsFailure">Whether it counts for <see cref="UpstreamServer.MaxFails"/>.</param>
/// <param name="IsError">Whether the server did not do its work, which includes errors that it reported itself. Null if that is not known.</param>
/// <param name="HeadMs">The time until the response began, or negative.</param>
/// <param name="TotalMs">The time until it was complete, or negative.</param>
public readonly record struct Outcome(bool IsFailure, bool? IsError, long HeadMs = -1, long TotalMs = -1);
