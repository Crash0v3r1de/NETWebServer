using System.Runtime.CompilerServices;
using System.Runtime.Versioning;

namespace NETWebServer.Platform;

/// <summary>
/// Work with the same rank as finished network operations. Waiting for it with <c>await</c> lets
/// everything that is already waiting go first. An object can be used again, but only by one at a time.
/// </summary>
/// <remarks>
/// On Windows the thread pool runs finished network operations before everything else that is
/// queued. While busy connections use all processors, ordinary work gets one turn about every
/// 30 milliseconds, so a hundred new clients would wait for seconds. On Linux both share one queue.
/// </remarks>
public sealed class PromptWork
{
    private readonly WorkItem _item = new();

    /// <summary>Queues work that is done once.</summary>
    public static void Queue(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        new WorkItem().Queue(work);
    }

    public Awaiter GetAwaiter() => new(this);

    public readonly struct Awaiter(PromptWork work) : ICriticalNotifyCompletion
    {
        public bool IsCompleted => false;

        public void GetResult()
        {
        }

        public void OnCompleted(Action continuation) => work._item.Queue(continuation);

        public void UnsafeOnCompleted(Action continuation) => work._item.Queue(continuation);
    }

    private sealed class WorkItem : Overlapped, IThreadPoolWorkItem
    {
        private Action? _work;

        public void Queue(Action work)
        {
            _work = work;
            if (!OperatingSystem.IsWindows() || !TryQueueWindows())
            {
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
            }
        }

        public void Execute()
        {
            // Cleared first, because the work may queue this object again.
            Action work = _work!;
            _work = null;
            work();
        }

        [SupportedOSPlatform("windows")]
        private unsafe bool TryQueueWindows()
        {
            // This object stays alive until Free, because the packed structure refers to it.
            NativeOverlapped* packed = UnsafePack(
                static (_, _, done) =>
                {
                    var item = (WorkItem)Unpack(done);
                    Free(done);
                    item.Execute();
                },
                null);
            if (ThreadPool.UnsafeQueueNativeOverlapped(packed))
            {
                return true;
            }

            Free(packed);
            return false;
        }
    }
}
