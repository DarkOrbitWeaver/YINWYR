using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Yinwyr.Views;

internal enum VoiceGestureResult { Stop, Cancel, Lock, Interrupted }

// Capture belongs to the top level so it survives the recording view replacing the chat.
internal sealed class VoiceRecordingGesture : IDisposable
{
    private const double Threshold = 72;
    private readonly TopLevel top;
    private readonly IPointer pointer;
    private readonly Point start;
    private readonly TaskCompletionSource<VoiceGestureResult> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool disposed;

    public Task<VoiceGestureResult> Result => result.Task;

    public VoiceRecordingGesture(TopLevel top, PointerPressedEventArgs press)
    {
        this.top = top;
        pointer = press.Pointer;
        start = press.GetPosition(top);
        top.AddHandler(InputElement.PointerMovedEvent, OnMove, RoutingStrategies.Tunnel, true);
        top.AddHandler(InputElement.PointerReleasedEvent, OnRelease, RoutingStrategies.Tunnel, true);
        top.AddHandler(InputElement.PointerCaptureLostEvent, OnLost, RoutingStrategies.Tunnel, true);
        pointer.Capture(top);
    }

    private void OnMove(object? sender, PointerEventArgs e)
    {
        if (e.Pointer.Id != pointer.Id || result.Task.IsCompleted) return;
        var position = e.GetPosition(top);
        double left = start.X - position.X, up = start.Y - position.Y;
        if (left >= Threshold && left >= up) result.TrySetResult(VoiceGestureResult.Cancel);
        else if (up >= Threshold) result.TrySetResult(VoiceGestureResult.Lock);
    }

    private void OnRelease(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer.Id == pointer.Id) result.TrySetResult(VoiceGestureResult.Stop);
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
        top.RemoveHandler(InputElement.PointerCaptureLostEvent, OnLost);
        if (pointer.Captured == top) pointer.Capture(null);
        result.TrySetResult(VoiceGestureResult.Cancel);
    }
}
