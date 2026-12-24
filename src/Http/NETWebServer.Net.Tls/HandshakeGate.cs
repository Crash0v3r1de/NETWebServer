namespace NETWebServer.Net.Tls;

/// <summary>
/// Limits the handshakes in progress. They are the most expensive thing that an unknown client can
/// ask for. A full gate ends the oldest one instead of making others wait: a real client needs a
/// moment, and those that stay are the ones that hold places on purpose.
/// </summary>
public sealed class HandshakeGate(int max)
{
    private readonly Lock _lock = new();
    private readonly LinkedList<TlsTransport> _inProgress = new();

    /// <summary>How many handshakes were ended to make room.</summary>
    public long Ended { get; private set; }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _inProgress.Count;
            }
        }
    }

    internal LinkedListNode<TlsTransport> Enter(TlsTransport transport)
    {
        TlsTransport? oldest = null;
        LinkedListNode<TlsTransport> place;
        lock (_lock)
        {
            if (_inProgress.Count >= max)
            {
                oldest = _inProgress.First!.Value;
                _inProgress.RemoveFirst();
                Ended++;
            }

            place = _inProgress.AddLast(transport);
        }

        oldest?.Abort();
        return place;
    }

    internal void Leave(LinkedListNode<TlsTransport> place)
    {
        lock (_lock)
        {
            if (place.List is not null)
            {
                _inProgress.Remove(place);
            }
        }
    }
}
