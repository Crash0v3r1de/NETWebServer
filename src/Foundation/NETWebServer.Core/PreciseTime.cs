using System.Diagnostics;

namespace NETWebServer.Core;

/// <summary>
/// A clock for short times. <see cref="Environment.TickCount64"/> costs less, but moves in steps of
/// about 16 milliseconds on Windows. The two have different starting points and cannot be mixed.
/// </summary>
public static class PreciseTime
{
    public static long Milliseconds => Stopwatch.GetTimestamp() / (Stopwatch.Frequency / 1000);
}
