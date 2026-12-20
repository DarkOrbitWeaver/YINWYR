using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Yinwyr.Views;

internal enum VoiceGestureResult { Stop, Cancel, Lock, Interrupted }

// Keep capture while the voice controls replace the composer under the finger.
internal sealed class VoiceRecordingGesture : IDisposable
{
    private static readonly TimeSpan HoldDelay = TimeSpan.FromMilliseconds(180);
    private const double Threshold = 72;
    private readonly TopLevel top;
    private readonly IPointer pointer;
    private readonly Point start;
    private readonly TaskCompletionSource<VoiceGestureResult> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool disposed;
    private bool armed;

    public Task<VoiceGestureResult> Result => result.Task;
    public event Action<double, double>? DragChanged;

    public VoiceRecordingGesture(TopLevel top, PointerPressedEventArgs press)
    {
        this.top = top;
        pointer = press.Pointer;
        start = press.GetPosition(top);
        top.AddHandler(InputElement.PointerMovedEvent, OnMove, RoutingStrategies.Tunnel, true);
        top.AddHandler(InputElement.PointerReleasedEvent, OnRelease, RoutingStrategies.Tunnel, true);
        top.PointerCaptureLost += OnLost;
        pointer.Capture(top);
    }

    public async Task<bool> WaitForHoldAsync()
    {
        await Task.WhenAny(Result, Task.Delay(HoldDelay));
        if (disposed || Result.IsCompleted || pointer.Captured != top) return false;
        armed = true;
        return true;
    }

    private void OnMove(object? sender, PointerEventArgs e)
    {
        if (e.Pointer.Id != pointer.Id || result.Task.IsCompleted) return;
        var position = e.GetPosition(top);
        double left = start.X - position.X, up = start.Y - position.Y;
        if (!armed)
        {
            if (Math.Abs(left) > 14 || Math.Abs(up) > 14) result.TrySetResult(VoiceGestureResult.Interrupted);
            return;
        }
        DragChanged?.Invoke(Math.Clamp(left / Threshold, 0, 1), Math.Clamp(up / Threshold, 0, 1));
        e.Handled = true;
        if (left >= Threshold && left >= up) result.TrySetResult(VoiceGestureResult.Cancel);
        else if (up >= Threshold) result.TrySetResult(VoiceGestureResult.Lock);
    }

    private void OnRelease(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer.Id != pointer.Id) return;
        e.Handled = true;
        result.TrySetResult(VoiceGestureResult.Stop);
    }

    private void OnLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (e.Pointer.Id == pointer.Id && ReferenceEquals(e.Source, top)) result.TrySetResult(VoiceGestureResult.Interrupted);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        top.RemoveHandler(InputElement.PointerMovedEvent, OnMove);
        top.RemoveHandler(InputElement.PointerReleasedEvent, OnRelease);
        top.PointerCaptureLost -= OnLost;
        if (pointer.Captured == top) pointer.Capture(null);
        result.TrySetResult(VoiceGestureResult.Cancel);
    }
}
