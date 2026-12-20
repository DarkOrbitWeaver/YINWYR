namespace Yinwyr.Core.Platform;

// Platform audio playback always reads decrypted bytes from memory. Implementations
// must not write plaintext media to temporary files and must stop on app lock.
public interface IMediaPlayback : IAsyncDisposable
{
    TimeSpan Position { get; }
    TimeSpan Duration { get; }
    bool IsPlaying { get; }
    double Volume { get; set; }
    double PlaybackRate { get; set; }
    event Action? StateChanged;
    event Action? PlaybackEnded;
    Task PlayAsync();
    void Pause();
    Task SeekAsync(TimeSpan position);
    Task StopAsync();
}

public sealed record AudioPlaybackItem(string EventId, string Name, string Title, int ByteCount, bool IsVoice = false);

public interface IMediaPlaybackHost
{
    Task<IMediaPlayback> OpenAudioAsync(byte[] bytes, string fileName, CancellationToken ct);
}
