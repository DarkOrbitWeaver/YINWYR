using Avalonia;
using Avalonia.Controls;
using Yinwyr.Core.Platform;

namespace Yinwyr.Views;

// Platform video playback reads decrypted bytes from memory. Implementations
// must not write plaintext media to temporary files and must stop on close, lock or sign-out.
public interface IVideoPlaybackHost
{
    MediaLibraryThumbnail? ReadPoster(byte[] bytes);
    IVideoPlaybackSession Open(byte[] bytes, string fileName, CancellationToken ct);
}

public interface IVideoPlaybackSession : IAsyncDisposable
{
    Control View { get; }
    bool IsReady { get; }
    string? Error { get; }
    int VideoWidth { get; }
    int VideoHeight { get; }
    TimeSpan Position { get; }
    TimeSpan Duration { get; }
    bool IsPlaying { get; }
    event Action? StateChanged;
    event Action? ToggleRequested;
    Task PlayAsync();
    void Pause();
    Task SeekAsync(TimeSpan position);
}

// Optional native surface gestures for viewers that need paging over embedded video.
public interface IVideoGestureSource
{
    event Action<double, double>? DragMoved;
    event Action<double, double>? DragEnded;
    event Action<double, double>? Tapped;
}
