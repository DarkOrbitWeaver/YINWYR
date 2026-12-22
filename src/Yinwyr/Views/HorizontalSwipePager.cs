using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Yinwyr.Views;

// One horizontal touch drag over a page surface. The current and adjacent
// visuals move together, then either commit once or settle back.
internal sealed class HorizontalSwipePager
{
    private readonly Control host;
    private readonly Border peekLayer;
    private readonly TranslateTransform currentOffset;
    private readonly TranslateTransform peekOffset;
    private readonly Func<bool> canStart;
    private readonly Func<Visual, bool>? canStartFrom;
    private readonly Func<int, Control?> peekFactory;
    private readonly Action<int>? commit;
    private readonly bool reduceMotion;
    private readonly Action? onActivity;
    private readonly Action? onSettled;
    private readonly int position;
    private readonly int count;
    private IPointer? pointer;
    private Point start;
    private double origin;
    private ulong pressTime, lastTime;
    private double lastX, velocity;
    private bool horizontal;
    private bool captured;
    private bool disposed;
    private bool committing;
    private bool settling;
    private int motionGeneration;
    private int peekIndex = -1;
    private bool caught;
    private int commitDirection, caughtCommit;

    internal HorizontalSwipePager(Control host, Border peekLayer,
        TranslateTransform currentOffset, TranslateTransform peekOffset, int position, int count,
        Func<bool> canStart, Func<Visual, bool>? canStartFrom, Func<int, Control?> peekFactory,
        Action<int>? commit, bool reduceMotion, Action? onActivity = null, Action? onSettled = null)
    {
        this.host = host;
        this.peekLayer = peekLayer;
        this.currentOffset = currentOffset;
        this.peekOffset = peekOffset;
        this.position = position;
        this.count = count;
        this.canStart = canStart;
        this.canStartFrom = canStartFrom;
        this.peekFactory = peekFactory;
        this.commit = commit;
        this.reduceMotion = reduceMotion;
        this.onActivity = onActivity;
        this.onSettled = onSettled;
        host.AddHandler(InputElement.PointerPressedEvent, OnPressed,
            Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        host.AddHandler(InputElement.PointerMovedEvent, OnMoved,
            Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        host.AddHandler(InputElement.PointerReleasedEvent, OnReleased,
            Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        host.PointerCaptureLost += OnCaptureLost;
        host.DetachedFromVisualTree += (_, _) => { disposed = true; Cancel(settle: false); };
    }

    internal bool IsDragging => pointer is not null && horizontal;
    internal bool IsInteracting => !disposed && (pointer is not null || committing || settling);
    internal bool IsPeeking => peekLayer.IsVisible;
    internal double DragOffset => currentOffset.X;
    internal Control? PeekContent => peekLayer.Child;

    internal static bool ShouldCommitSwipe(double deltaX, double deltaY, double velocityX, double pageWidth)
    {
        if (Math.Abs(deltaX) < 24 || Math.Abs(deltaX) < Math.Abs(deltaY) * 1.5) return false;
        // Flicking back toward the start cancels, however far the page has moved.
        if (Math.Sign(deltaX) * velocityX <= -400) return false;
        double threshold = Math.Clamp(pageWidth * 0.18, 56, 120);
        double velocity = Math.Sign(deltaX) * velocityX > 0 ? Math.Abs(velocityX) : 0;
        double projected = Math.Abs(deltaX) + Math.Clamp(velocity * 0.10, 0, 120);
        return projected >= threshold && (Math.Abs(deltaX) >= threshold * 0.55 || velocity >= 650);
    }

    internal void Cancel(bool settle)
    {
        var active = pointer;
        pointer = null;
        horizontal = caught = false;
        settling = false;
        if (captured && active is not null) active.Capture(null);
        captured = false;
        if (!settle || reduceMotion || disposed)
        {
            motionGeneration++;
            currentOffset.X = 0;
            ResetPeek();
            if (!disposed) onSettled?.Invoke();
            return;
        }
        if (Math.Abs(currentOffset.X) < 0.01)
        {
            currentOffset.X = 0;
            ResetPeek();
            onSettled?.Invoke();
            return;
        }
        double pageWidth = Math.Max(1, host.Bounds.Width);
        double peekEnd = peekOffset.X >= 0 ? pageWidth : -pageWidth;
        AnimateTo(0, peekEnd, () => { ResetPeek(); onSettled?.Invoke(); });
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (disposed || pointer is not null || e.Pointer.Type != PointerType.Touch || !e.Pointer.IsPrimary)
            return;
        if (!canStart()) return;
        if (!settling && canStartFrom is not null && e.Source is Visual source && !canStartFrom(source)) return;
        pointer = e.Pointer;
        start = e.GetPosition(host);
        origin = currentOffset.X;
        pressTime = lastTime = e.Timestamp;
        lastX = velocity = 0;
        motionGeneration++;
        horizontal = caught = settling;
        if (caught)
        {
            // This finger holds the moving page, and its release decides where it goes.
            caughtCommit = committing ? commitDirection : 0;
            settling = committing = false;
            e.Pointer.Capture(host);
            captured = e.Pointer.Captured == host;
            e.Handled = true;
            return;
        }
        captured = false;
        currentOffset.Transitions = null;
        peekOffset.Transitions = null;
        ResetPeek();
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (pointer != e.Pointer) return;
        if (disposed || !canStart())
        {
            Cancel(settle: true);
            return;
        }
        var delta = e.GetPosition(host) - start;
        if (!horizontal)
        {
            if (Math.Abs(delta.Y) > 10 && Math.Abs(delta.Y) >= Math.Abs(delta.X))
            {
                Cancel(settle: true);
                return;
            }
            if (Math.Abs(delta.X) < 8 || Math.Abs(delta.X) <= Math.Abs(delta.Y) * 1.2) return;
            horizontal = true;
            onActivity?.Invoke();
            if (!captured)
            {
                e.Pointer.Capture(host);
                captured = true;
            }
        }
        if (e.Timestamp > lastTime)
        {
            double speed = (delta.X - lastX) * 1000 / (e.Timestamp - lastTime);
            velocity = lastX == 0 ? speed : velocity * 0.35 + speed * 0.65;
            lastTime = e.Timestamp;
            lastX = delta.X;
        }
        double pageWidth = Math.Max(1, host.Bounds.Width);
        double travel = origin + delta.X;
        int direction = travel < 0 ? 1 : -1;
        int target = position + direction;
        bool canPage = target >= 0 && target < count;
        double offset = Math.Clamp(canPage ? travel : travel * 0.22, -pageWidth, pageWidth);
        onActivity?.Invoke();
        if (!reduceMotion)
        {
            currentOffset.X = offset;
            if (canPage)
            {
                if (peekIndex != target || !peekLayer.IsVisible)
                {
                    peekIndex = target;
                    peekLayer.Child = peekFactory(target);
                    peekLayer.IsVisible = peekLayer.Child is not null;
                }
                if (peekLayer.IsVisible) peekOffset.X = offset + direction * pageWidth;
            }
            else ResetPeek();
        }
        e.Handled = true;
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (pointer != e.Pointer) return;
        var delta = e.GetPosition(host) - start;
        bool wasHorizontal = horizontal, wasCaught = caught;
        pointer = null;
        if (captured)
        {
            e.Pointer.Capture(null);
            captured = false;
        }
        horizontal = caught = false;
        if (!wasHorizontal)
        {
            Cancel(settle: true);
            return;
        }
        onActivity?.Invoke();
        e.Handled = true;
        double pageWidth = Math.Max(1, host.Bounds.Width);
        if (wasCaught && Math.Abs(delta.X) < 8)
        {
            // A tap on a caught page lets it finish where it was heading.
            if (caughtCommit != 0) CommitPage(caughtCommit, pageWidth);
            else Cancel(settle: true);
            return;
        }
        if (e.Timestamp > lastTime + 90) velocity = 0;
        else if (!wasCaught && e.Timestamp > pressTime && e.Timestamp - pressTime <= 180 && delta.X * velocity >= 0)
            velocity = delta.X * 1000 / (e.Timestamp - pressTime);
        double travel = origin + delta.X;
        int direction = travel < 0 ? 1 : -1;
        int target = position + direction;
        bool canPage = target >= 0 && target < count;
        bool go = canPage && ShouldCommitSwipe(travel, delta.Y, velocity, pageWidth);
        if (reduceMotion)
        {
            ResetPeek();
            if (go) commit?.Invoke(direction);
            onSettled?.Invoke();
            return;
        }
        if (go) CommitPage(direction, pageWidth);
        else
        {
            double peekEnd = peekOffset.X >= 0 ? pageWidth : -pageWidth;
            AnimateTo(0, peekEnd, () => { ResetPeek(); onSettled?.Invoke(); });
        }
    }

    private void CommitPage(int direction, double pageWidth)
    {
        commitDirection = direction;
        committing = true;
        AnimateTo(direction > 0 ? -pageWidth : pageWidth, 0, () =>
        {
            committing = false;
            if (disposed) return;
            ResetPeek();
            commit?.Invoke(direction);
            // The owner normally replaces this page. If it keeps it, bring it back.
            if (!disposed) currentOffset.X = 0;
            onSettled?.Invoke();
        });
    }

    private void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (pointer != e.Pointer) return;
        Cancel(settle: true);
    }

    private void AnimateTo(double targetX, double targetPeek, Action? done)
    {
        int generation = ++motionGeneration;
        if (reduceMotion || TopLevel.GetTopLevel(host) is not { } top ||
            MotionPrefs.GalleryIn(false) is not { TotalMilliseconds: > 0 } duration)
        {
            settling = false;
            currentOffset.X = targetX;
            if (peekLayer.IsVisible) peekOffset.X = targetPeek;
            done?.Invoke();
            return;
        }
        settling = true;
        double fromX = currentOffset.X, fromPeek = peekOffset.X;
        TimeSpan? started = null;
        void Frame(TimeSpan now)
        {
            if (generation != motionGeneration || disposed || !host.IsAttachedToVisualTree()) return;
            started ??= now;
            double t = Math.Clamp((now - started.Value).TotalMilliseconds / duration.TotalMilliseconds, 0, 1);
            double eased = 1 - Math.Pow(1 - t, 3);
            currentOffset.X = fromX + (targetX - fromX) * eased;
            if (peekLayer.IsVisible) peekOffset.X = fromPeek + (targetPeek - fromPeek) * eased;
            if (t < 1)
            {
                top.RequestAnimationFrame(Frame);
                return;
            }
            settling = false;
            currentOffset.X = targetX;
            if (peekLayer.IsVisible) peekOffset.X = targetPeek;
            done?.Invoke();
        }
        top.RequestAnimationFrame(Frame);
    }

    private void ResetPeek()
    {
        peekIndex = -1;
        peekLayer.IsVisible = false;
        peekLayer.Child = null;
        peekOffset.X = 0;
    }
}
