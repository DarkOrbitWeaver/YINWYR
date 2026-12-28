using System.Diagnostics;
#if YINWYR_PERFORMANCE_TRACE
using System.Collections.Concurrent;
#endif

namespace Yinwyr.Android;

internal readonly struct AndroidTraceScope : IDisposable
{
#if YINWYR_PERFORMANCE_TRACE
    private readonly bool active;
#endif

    public AndroidTraceScope(string name)
    {
#if YINWYR_PERFORMANCE_TRACE
        active = global::Android.OS.Trace.IsEnabled;
        if (active) global::Android.OS.Trace.BeginSection(name);
#endif
    }

    public void Dispose()
    {
#if YINWYR_PERFORMANCE_TRACE
        if (active) global::Android.OS.Trace.EndSection();
#endif
    }

    [Conditional("YINWYR_PERFORMANCE_TRACE")]
    public static void Mark(string stage)
    {
        if (!global::Android.OS.Trace.IsEnabled) return;
        global::Android.OS.Trace.BeginSection("YINWYR " + stage);
        global::Android.OS.Trace.EndSection();
    }
}

#if YINWYR_PERFORMANCE_TRACE
internal static class AndroidPerformanceTrace
{
    private sealed record Names(string Section, string First, string Second);
    private static readonly ConcurrentDictionary<string, Names> StageNames = new(StringComparer.Ordinal);

    public static void Record(string stage, long first, long second)
    {
        if (!global::Android.OS.Trace.IsEnabled) return;
        var names = StageNames.GetOrAdd(stage, static name =>
            new Names("YINWYR " + name, "YINWYR " + name + " first", "YINWYR " + name + " second"));
        global::Android.OS.Trace.BeginSection(names.Section);
        try
        {
            global::Android.OS.Trace.SetCounter(names.First, first);
            global::Android.OS.Trace.SetCounter(names.Second, second);
        }
        finally { global::Android.OS.Trace.EndSection(); }
    }
}
#endif
