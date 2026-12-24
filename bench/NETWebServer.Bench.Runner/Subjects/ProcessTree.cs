using System.Diagnostics;
using NETWebServer.Bench.Common;

namespace NETWebServer.Bench.Runner.Subjects;

/// <summary>Counters for a program with worker processes, added up.</summary>
internal static class ProcessTree
{
    public static Counters Read(Process root)
    {
        if (root.HasExited)
        {
            throw new SubjectFailedException("the subject stopped by itself");
        }

        root.Refresh();
        Counters sum = Counters.ReadProcess(root);
        foreach (int id in Children(root))
        {
            try
            {
                using Process child = Process.GetProcessById(id);
                Counters c = Counters.ReadProcess(child);
                sum = sum with
                {
                    WorkingSetBytes = sum.WorkingSetBytes + c.WorkingSetBytes,
                    PrivateBytes = sum.PrivateBytes + c.PrivateBytes,
                    UserMs = sum.UserMs + c.UserMs,
                    KernelMs = sum.KernelMs + c.KernelMs,
                    Threads = sum.Threads + c.Threads,
                    Handles = sum.Handles + c.Handles,
                };
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException)
            {
                // The worker ended between the two calls.
            }
        }

        return sum;
    }

    private static IEnumerable<int> Children(Process root)
    {
        if (OperatingSystem.IsLinux())
        {
            return File.ReadAllText($"/proc/{root.Id}/task/{root.Id}/children").Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse);
        }

        // Windows gives no parent without native calls. The same program started later is a worker.
        string path = root.MainModule!.FileName;
        return Process.GetProcessesByName(root.ProcessName)
            .Where(p => p.Id != root.Id && p.StartTime >= root.StartTime && p.MainModule?.FileName == path).Select(p => p.Id);
    }
}
