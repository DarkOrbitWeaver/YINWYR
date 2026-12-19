using Yinwyr.Core.Calls;

namespace Yinwyr.Core.Platform;

// Platform-owned media endpoint for one direct call. Implementations capture and
// play media, own SFrame keys through AccountLifecycle, and stop all media on lock.
public interface ICallMedia : IAsyncDisposable
{
    DirectCallSession Call { get; }
    CallConnectionState State { get; }
    bool IsMuted { get; }
    bool IsDeafened { get; }
    bool CanUseVideo { get; }
    bool CanUseScreenShare { get; }
    CallVideoSourceKind? ActiveLocalVideoKind { get; }
    CallTrackKind? ActiveRemoteVideoKind { get; }
    event Action<CallConnectionState>? StateChanged;
    event Action<string>? Failed;
    event Action? VideoStateChanged;
    event Action<CallVideoFrame>? VideoFrame;
    event Action<string>? VideoFailed;
    Task StartAsync(CancellationToken ct);
    void SetMuted(bool muted);
    void SetDeafened(bool deafened);
    Task SetVideoSourceAsync(CallVideoSourceKind? source, CancellationToken ct);
    Task<bool> HangUpAsync();
    Task StopAsync();
#if DEBUG
    int DebugTransmitFrames { get; }
    int DebugReceiveFrames { get; }
    int DebugDecryptFailures { get; }
#endif
}