using Android.Views;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Yinwyr.Views;

namespace Yinwyr.Android;

public partial class MainActivity
{
    private StartupDrawListener? startupDrawListener;
    private bool startupReportPending;
    private bool startupReported;

    private bool HasActionableStartupContent() => resumed && (host?.Content switch
    {
        LoginView login => login.HasActionableEntry,
        AppShellView or PinLockView => true,
        _ => false
    });

    private bool IsStartupContentAttached() => host?.Content is Control view &&
        view.IsAttachedToVisualTree() && view.IsEffectivelyVisible && view.IsMeasureValid && view.IsArrangeValid;

    private void ScheduleFullyDrawn()
    {
        if (startupReported || startupReportPending || startupDrawListener is not null || !HasActionableStartupContent()) return;
        var observer = Window?.DecorView?.ViewTreeObserver;
        if (observer is null || !observer.IsAlive) return;
        var listener = new StartupDrawListener(this, observer);
        startupDrawListener = listener;
        observer.AddOnPreDrawListener(listener);
        Window?.DecorView?.Invalidate();
    }

    private bool OnStartupPreDraw()
    {
        if (!HasActionableStartupContent())
        {
            RemoveStartupDrawListener();
            return true;
        }
        if (!IsStartupContentAttached()) return true;

        RemoveStartupDrawListener();
        startupReportPending = true;
        Window!.DecorView!.Post(() =>
        {
            startupReportPending = false;
            if (IsFinishing || IsDestroyed) return;
            if (!HasActionableStartupContent() || !IsStartupContentAttached())
            {
                ScheduleFullyDrawn();
                return;
            }
            startupReported = true;
            ReportFullyDrawn();
            AndroidTraceScope.Mark("fully-drawn");
        });
        return true;
    }

    private void RemoveStartupDrawListener()
    {
        var listener = startupDrawListener;
        startupDrawListener = null;
        if (listener?.Observer.IsAlive == true) listener.Observer.RemoveOnPreDrawListener(listener);
    }

    private sealed class StartupDrawListener(MainActivity activity, ViewTreeObserver observer)
        : Java.Lang.Object, ViewTreeObserver.IOnPreDrawListener
    {
        public ViewTreeObserver Observer { get; } = observer;
        public bool OnPreDraw() => activity.OnStartupPreDraw();
    }
}
