using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Yinwyr.Views;

// Avalonia's Android scroller follows the finger but this build does not apply a
// fling after touch release. Watch the scroll gesture's actual offset motion and
// hand off to a short, bounded inertia motion on the same ScrollViewer.
public static class ScrollMomentum
{
    private static readonly ConditionalWeakTable<InputElement, object> attached = new();
    private const double MinFlingSpeed = 430;
    private const double StopSpeed = 35;
    private const double FrictionPerSecond = 3.0;

    public static void Attach(InputElement root)
    {
        if (!OperatingSystem.IsAndroid() || attached.TryGetValue(root, out _)) return;
        attached.Add(root, new object());

        ScrollViewer? target = null;
        Vector lastOffset = default;
        double lastTime = 0, velocityX = 0, velocityY = 0;
        FlingState? fling = null;

        void CancelFling()
        {
            if (fling is not null) fling.Active = false;
            fling = null;
        }

        double Now() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

        root.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (e.Pointer.Type != PointerType.Touch) return;
            CancelFling();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        root.AddHandler(InputElement.ScrollGestureEvent, (_, e) =>
        {
            if (e is not ScrollGestureEventArgs args || e.Source is not Visual source) return;
            var scroll = FindScroll(source);
            if (scroll is null) return;
            double now = Now();
            double dt = now - lastTime;
            var offset = scroll.Offset;
            if (!ReferenceEquals(scroll, target) || dt <= 0.001 || dt > 0.25)
            {
                velocityX = velocityY = 0;
            }
            else
            {
                double sampleX = (offset.X - lastOffset.X) / dt;
                double sampleY = (offset.Y - lastOffset.Y) / dt;
                velocityX = velocityX * 0.35 + sampleX * 0.65;
                velocityY = velocityY * 0.35 + sampleY * 0.65;
            }
            target = scroll;
            lastOffset = offset;
            lastTime = now;
        }, RoutingStrategies.Bubble, handledEventsToo: true);

        root.AddHandler(InputElement.ScrollGestureInertiaStartingEvent, (_, e) => e.Handled = true,
            RoutingStrategies.Tunnel, handledEventsToo: true);

        root.AddHandler(InputElement.ScrollGestureEndedEvent, (_, _) =>
        {
            if (target is null || Now() - lastTime > 0.14) return;
            bool vertical = Math.Abs(velocityY) >= Math.Abs(velocityX);
            if (vertical) velocityX = 0; else velocityY = 0;
            if (Math.Abs(velocityX) < MinFlingSpeed && Math.Abs(velocityY) < MinFlingSpeed) return;
            CancelFling();
            fling = StartFling(target, velocityX, velocityY);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private static ScrollViewer? FindScroll(Visual source)
    {
        for (var node = source; node is not null; node = node.GetVisualParent())
        {
            if (node is AttachmentImageView) return null;
            if (node is ScrollViewer scroll && scroll.IsEffectivelyVisible &&
                (scroll.Extent.Height > scroll.Viewport.Height + 1 || scroll.Extent.Width > scroll.Viewport.Width + 1))
                return scroll;
        }
        return null;
    }

    private sealed class FlingState
    {
        public bool Active { get; set; } = true;
    }

    private static FlingState? StartFling(ScrollViewer scroll, double velocityX, double velocityY)
    {
        if (TopLevel.GetTopLevel(scroll) is not { } top) return null;
        var state = new FlingState();
        TimeSpan? lastFrame = null;
        void Frame(TimeSpan now)
        {
            if (!state.Active) return;
            if (!scroll.IsAttachedToVisualTree() || !scroll.IsEffectivelyVisible)
            {
                state.Active = false;
                return;
            }
            if (lastFrame is { } previous)
            {
                double dt = Math.Clamp((now - previous).TotalSeconds, 0.001, 0.05);
                var maximum = scroll.ScrollBarMaximum;
                var offset = scroll.Offset;
                double nextX = offset.X + velocityX * dt;
                double nextY = offset.Y + velocityY * dt;
                double clampedX = Math.Clamp(nextX, 0, Math.Max(0, maximum.X));
                double clampedY = Math.Clamp(nextY, 0, Math.Max(0, maximum.Y));
                if (Math.Abs(clampedX - nextX) > 0.05) velocityX = 0;
                if (Math.Abs(clampedY - nextY) > 0.05) velocityY = 0;
                if (Math.Abs(clampedX - offset.X) > 0.001 || Math.Abs(clampedY - offset.Y) > 0.001)
                    scroll.Offset = new Vector(clampedX, clampedY);
                double decay = Math.Exp(-FrictionPerSecond * dt);
                velocityX *= decay;
                velocityY *= decay;
                if (Math.Abs(velocityX) < StopSpeed && Math.Abs(velocityY) < StopSpeed)
                {
                    state.Active = false;
                    return;
                }
            }
            lastFrame = now;
            top.RequestAnimationFrame(Frame);
        }
        top.RequestAnimationFrame(Frame);
        return state;
    }
}
