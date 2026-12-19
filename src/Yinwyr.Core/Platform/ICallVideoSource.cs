namespace Yinwyr.Core.Platform;

public enum CallVideoSourceKind
{
    Camera = 1,
    Screen = 2,
}

// Platform capture source for one local video track. FrameReady carries a contiguous
// I420 buffer and is raised synchronously; the buffer is only valid during the call.
public interface ICallVideoSource : IDisposable
{
    CallVideoSourceKind Kind { get; }
    int Width { get; }
    int Height { get; }
    int FramesPerSecond { get; }
    event Action<byte[]>? FrameReady;
    event Action<Exception>? Failed;
    Task StartAsync(CancellationToken ct);
    Task StopAsync();
}