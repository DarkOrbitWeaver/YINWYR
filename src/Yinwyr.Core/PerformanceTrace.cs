#if YINWYR_PERFORMANCE_TRACE
using System.Diagnostics;
using System.Diagnostics.Tracing;

namespace Yinwyr.Core;

public static class PerformanceTrace
{
    public static Action<string, long, long>? Sink { get; set; }

    public static long Timestamp() => Stopwatch.GetTimestamp();

    public static long Microseconds(long start, long end) =>
        (long)Stopwatch.GetElapsedTime(start, end).TotalMicroseconds;

    public static void Record(string stage, long first, long second = 0)
    {
        if (OperatingSystem.IsWindows() && WindowsEvents.Log.IsEnabled())
            WindowsEvents.Log.Stage(stage, first, second);
        Sink?.Invoke(stage, first, second);
    }

    [EventSource(Name = "Yinwyr-Performance", Guid = "71868013-8e75-443a-9da0-c2783f140e48")]
    private sealed class WindowsEvents : EventSource
    {
        public static readonly WindowsEvents Log = new();

        [Event(1, Level = EventLevel.Informational)]
        public void Stage(string stage, long first, long second) => WriteEvent(1, stage, first, second);
    }
}
#endif
