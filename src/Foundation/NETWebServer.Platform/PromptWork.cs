using System.Runtime.Versioning;

namespace NETWebServer.Platform;

/// <summary>
/// Queues work with the same rank as finished network operations.
/// </summary>
/// <remarks>
/// On Windows the thread pool runs finished network operations before everything else that is
/// queued. While busy connections use all processors, ordinary work gets one turn about every
/// 30 milliseconds, so a hundred new clients would wait for seconds. On Linux both share one queue.
/// </remarks>
public static class PromptWork
{
    public static void Queue<T>(Action<T> run, T state)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(run);
        if (OperatingSystem.IsWindows())
        {
            QueueWindows(new Item<T>(run, state));
        }
        else
        {
            ThreadPool.UnsafeQueueUserWorkItem(run, state, preferLocal: false);
        }
    }

    [SupportedOSPlatform("windows")]
    private static unsafe void QueueWindows(Item item)
    {
        // The item stays alive until Free, because the packed structure refers to it.
        NativeOverlapped* packed = item.UnsafePack(
            static (_, _, done) =>
            {
                var item = (Item)Overlapped.Unpack(done);
                Overlapped.Free(done);
                item.Run();
            },
            null);
        if (!ThreadPool.UnsafeQueueNativeOverlapped(packed))
        {
            Overlapped.Free(packed);
            ThreadPool.UnsafeQueueUserWorkItem(static i => i.Run(), item, preferLocal: false);
        }
    }

    private abstract class Item : Overlapped
    {
        public abstract void Run();
    }

    private sealed class Item<T>(Action<T> run, T state) : Item
    {
        public override void Run() => run(state);
    }
}
