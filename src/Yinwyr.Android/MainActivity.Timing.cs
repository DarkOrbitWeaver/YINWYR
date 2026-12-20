#if DEBUG && YINWYR_LOCAL_WORKER
using Android.OS;
using Android.Views;

namespace Yinwyr.Android;

public partial class MainActivity
{
    private bool movePending;

    public override bool DispatchTouchEvent(MotionEvent? e)
    {
        if (e is null) return base.DispatchTouchEvent(e);
        var action = e.ActionMasked;
        long start = SystemClock.UptimeMillis();
        long input = e.EventTime;
        bool handled = base.DispatchTouchEvent(e);
        if (action != MotionEventActions.Move || !movePending)
            MeasureInput(action switch
            {
                MotionEventActions.Down => "down",
                MotionEventActions.Up => "up",
                MotionEventActions.Move => "move",
                _ => "other"
            }, input, start);
        return handled;
    }

    public override bool DispatchKeyEvent(KeyEvent? e)
    {
        long start = SystemClock.UptimeMillis();
        bool handled = base.DispatchKeyEvent(e);
        if (e is not null) MeasureInput("key", e.EventTime, start);
        return handled;
    }

    // One sample per frame during drags. Never log coordinates, key codes or view content.
    private void MeasureInput(string kind, long input, long start)
    {
        if (backRoot is not { } root) return;
        long end = SystemClock.UptimeMillis();
        if (kind == "move") movePending = true;
        root.RequestAnimationFrame(_ =>
        {
            long frame = SystemClock.UptimeMillis();
            if (kind == "move") movePending = false;
            global::Android.Util.Log.Info("YinwyrInput",
                $"{kind} queue={start - input} dispatch={end - start} callback={frame - input}");
        });
    }
}
#endif
