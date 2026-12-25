using System.Threading.Tasks.Sources;

namespace NETWebServer.Platform;

/// <summary>
/// One wait at a time for something that another flow does. It can be used again and allocates
/// nothing. Whoever waits goes on in its own turn, so <see cref="Set"/> may be called inside a lock.
/// </summary>
public sealed class Signal : IValueTaskSource<bool>
{
    private readonly Lock _gate = new();
    private readonly PromptWork _turn = new();
    private readonly Action _resume;
    private Action<object?>? _continuation;
    private object? _state;
    private short _version;
    private bool _isSet = true;
    private bool _result;

    public Signal() => _resume = Resume;

    /// <summary>Starts a new wait. Await the result exactly once.</summary>
    public ValueTask<bool> Arm()
    {
        lock (_gate)
        {
            _isSet = false;
            _continuation = null;
            return new ValueTask<bool>(this, ++_version);
        }
    }

    /// <summary>Ends the wait. It does nothing when nobody waits.</summary>
    public void Set(bool result)
    {
        lock (_gate)
        {
            if (_isSet)
            {
                return;
            }

            _isSet = true;
            _result = result;
            if (_continuation is null)
            {
                return;
            }
        }

        _turn.GetAwaiter().UnsafeOnCompleted(_resume);
    }

    public ValueTaskSourceStatus GetStatus(short token)
    {
        Check(token);
        lock (_gate)
        {
            return _isSet ? ValueTaskSourceStatus.Succeeded : ValueTaskSourceStatus.Pending;
        }
    }

    public bool GetResult(short token)
    {
        Check(token);
        return _result;
    }

    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        Check(token);
        lock (_gate)
        {
            _continuation = continuation;
            _state = state;
            if (!_isSet)
            {
                return;
            }
        }

        _turn.GetAwaiter().UnsafeOnCompleted(_resume);
    }

    private void Resume()
    {
        Action<object?> continuation = _continuation!;
        object? state = _state;
        _continuation = null;
        _state = null;
        continuation(state);
    }

    private void Check(short token)
    {
        if (token != _version)
        {
            throw new InvalidOperationException("This wait is over.");
        }
    }
}
