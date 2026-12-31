using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Yinwyr.Views;

// One touch drag that pulls a card away from its resting place, then dismisses it
// or settles it back. The full player, the profile card and touch sheets share it.
internal sealed class SwipeDismissal
{
    private readonly Control surface, card;
    private readonly bool vertical;
    private readonly TimeSpan settle;
    private readonly Func<PointerPressedEventArgs, bool> canStart;
    private readonly Func<double, double, bool> shouldDismiss;
    private readonly Action dismiss;
    private readonly Func<bool> reduceMotion;
    private readonly Action<bool>? showBehind;
    private readonly Func<bool>? canKeepDragging;
    private TranslateTransform? offset;
    private IPointer? pointer;
    private Point start;
    private double origin, last, velocity;
    private ulong pressTime, lastTime;
    private bool dragging;
    private int motion;

    // Touches are read on surface and move card. shouldDismiss gets the distance the
    // card has travelled and its release speed, both positive toward dismissal.
    internal SwipeDismissal(Control surface, Control card, bool vertical, TimeSpan settle,
        Func<PointerPressedEventArgs, bool> canStart, Func<double, double, bool> shouldDismiss,
        Action dismiss, Func<bool> reduceMotion, Action<bool>? showBehind = null,
        Func<bool>? canKeepDragging = null)
    {
        this.surface = surface;
        this.card = card;
        this.vertical = vertical;
        this.settle = settle;
        this.canStart = canStart;
        this.shouldDismiss = shouldDismiss;
        this.dismiss = dismiss;
        this.reduceMotion = reduceMotion;
        this.showBehind = showBehind;
        this.canKeepDragging = canKeepDragging;
        surface.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        surface.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        surface.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        surface.PointerCaptureLost += OnCaptureLost;
        surface.DetachedFromVisualTree += (_, _) => Reset();
    }

    private double Position => offset is null ? 0 : vertical ? offset.Y : offset.X;

    // Drops any drag or settle in progress and puts the card back at rest.
    internal void Reset()
    {
        motion++;
        LetGo();
        if (offset is null) return;
        if (ReferenceEquals(card.RenderTransform, offset)) card.RenderTransform = null;
        offset = null;
        showBehind?.Invoke(false);
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (pointer is not null || e.Pointer.Type != PointerType.Touch || !e.Pointer.IsPrimary) return;
        bool moving = offset is not null;
        if (!moving && !canStart(e)) return;
        motion++;
        pointer = e.Pointer;
        start = e.GetPosition(null);
        origin = Position;
        pressTime = lastTime = e.Timestamp;
        last = velocity = 0;
        // A touch on a card that is still settling holds it where it is.
        if (moving && Take()) e.Handled = true;
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (pointer != e.Pointer) return;
        if (canKeepDragging?.Invoke() == false) { Reset(); return; }
        var delta = e.GetPosition(null) - start;
        double along = vertical ? delta.Y : delta.X;
        double across = Math.Abs(vertical ? delta.X : delta.Y);
        if (!dragging && (along < -8 || (across >= 8 && across > Math.Abs(along) * 1.2)))
        {
            pointer = null;
            return;
        }
        if (!dragging && (along < 8 || along < across * 1.2 || !Take())) return;
        if (e.Timestamp > lastTime)
        {
            double speed = (along - last) * 1000 / (e.Timestamp - lastTime);
            velocity = last == 0 ? speed : velocity * 0.35 + speed * 0.65;
            lastTime = e.Timestamp;
            last = along;
        }
        if (!reduceMotion()) MoveTo(Math.Max(0, origin + along));
        e.Handled = true;
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (pointer != e.Pointer) return;
        bool dragged = dragging;
        var delta = e.GetPosition(null) - start;
        double along = vertical ? delta.Y : delta.X;
        LetGo();
        if (!dragged) return;
        e.Handled = true;
        if (canKeepDragging?.Invoke() == false) { Reset(); return; }
        if (e.Timestamp > lastTime + 90) velocity = 0;
        // A fast flick can arrive as one coalesced move before release.
        else if (e.Timestamp > pressTime && e.Timestamp - pressTime <= 200 && along * velocity >= 0)
            velocity = along * 1000 / (e.Timestamp - pressTime);
        Finish(shouldDismiss(origin + along, velocity));
    }

    private void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (pointer != e.Pointer) return;
        bool dragged = dragging;
        LetGo();
        if (dragged) Finish(away: false);
    }

    private bool Take()
    {
        pointer!.Capture(surface);
        return dragging = pointer?.Captured == surface;
    }

    private void LetGo()
    {
        var active = pointer;
        pointer = null;
        dragging = false;
        if (active?.Captured == surface) active.Capture(null);
    }

    private void MoveTo(double position)
    {
        if (offset is null)
        {
            card.RenderTransform = offset = new TranslateTransform();
            showBehind?.Invoke(true);
        }
        if (vertical) offset.Y = position; else offset.X = position;
    }

    private void Finish(bool away)
    {
        int generation = ++motion;
        if (offset is null || reduceMotion() || TopLevel.GetTopLevel(card) is not { } top)
        {
            Reset();
            if (away) dismiss();
            return;
        }
        double from = Position;
        double target = away ? (vertical ? card.Bounds.Height : card.Bounds.Width) + 24 : 0;
        TimeSpan? started = null;
        void Frame(TimeSpan now)
        {
            if (generation != motion) return;
            if (!card.IsAttachedToVisualTree() || !card.IsEffectivelyVisible || canKeepDragging?.Invoke() == false)
            {
                Reset();
                return;
            }
            started ??= now;
            double t = Math.Clamp((now - started.Value) / settle, 0, 1);
            MoveTo(from + (target - from) * (1 - Math.Pow(1 - t, 3)));
            if (t < 1) { top.RequestAnimationFrame(Frame); return; }
            Reset();
            if (away) dismiss();
        }
        top.RequestAnimationFrame(Frame);
    }
}
