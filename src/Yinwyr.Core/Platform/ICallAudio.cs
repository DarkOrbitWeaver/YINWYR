namespace Yinwyr.Core.Platform;

// Platform audio endpoint for calls. Frames are 20 ms, 48 kHz stereo PCM.
public interface ICallAudio : IDisposable
{
    event Action<short[]>? FrameCaptured;
    event Action<Exception>? Failed;
    bool Muted { get; }
    Task StartAsync(CancellationToken ct);
    void SetMuted(bool muted);
    void EnqueuePlayback(ReadOnlySpan<short> samples);
    void ClearPlayback();
    Task StopAsync();
}
