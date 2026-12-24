using System.Diagnostics.CodeAnalysis;

namespace NETWebServer.Core;

/// <summary>Keeps objects for reuse. The caller must reset an object before returning it.</summary>
public sealed class ObjectPool<T>
    where T : class
{
    private readonly Func<T> _create;
    private readonly Stripe[] _stripes;

    /// <param name="create">Creates an object when none is free.</param>
    /// <param name="maxKept">About how many unused objects to keep. The rest go to the garbage collector.</param>
    public ObjectPool(Func<T> create, int maxKept = 1024)
    {
        _create = create;
        _stripes = new Stripe[Math.Clamp(Environment.ProcessorCount, 1, 16)];
        for (int i = 0; i < _stripes.Length; i++)
        {
            _stripes[i] = new Stripe(Math.Max(maxKept / _stripes.Length, 4));
        }
    }

    public T Rent()
    {
        // Objects often return on another processor than they were rented on, so an empty stripe
        // here does not mean that no object is free.
        int start = Thread.GetCurrentProcessorId();
        for (int i = 0; i < _stripes.Length; i++)
        {
            Stripe stripe = _stripes[(start + i) % _stripes.Length];
            if (stripe.LooksEmpty)
            {
                continue;
            }

            lock (stripe)
            {
                if (stripe.TryPop(out T? item))
                {
                    return item;
                }
            }
        }

        return _create();
    }

    public void Return(T item)
    {
        Stripe stripe = Current;
        lock (stripe)
        {
            stripe.Push(item);
        }
    }

    private Stripe Current => _stripes[Thread.GetCurrentProcessorId() % _stripes.Length];

    private sealed class Stripe(int capacity)
    {
        private readonly T?[] _items = new T?[capacity];
        private int _count;

        public bool LooksEmpty => Volatile.Read(ref _count) == 0;

        public void Push(T item)
        {
            if (_count < _items.Length)
            {
                _items[_count++] = item;
            }
        }

        public bool TryPop([NotNullWhen(true)] out T? item)
        {
            if (_count == 0)
            {
                item = null;
                return false;
            }

            item = _items[--_count]!;
            _items[_count] = null;
            return true;
        }
    }
}
