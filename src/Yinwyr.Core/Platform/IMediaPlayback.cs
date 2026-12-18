namespace Yinwyr.Core.Platform;

// Platform audio playback always reads decrypted bytes from memory. Implementations
// must not write plaintext media to temporary files and must stop on app lock.
public interface IMediaPlayback : IAsyncDisposable
{
    TimeSpan Position { get; }
    TimeSpan Duration { get; }
    bool IsPlaying { get; }
    event Action? StateChanged;
    Task PlayAsync();
    void Pause();
    Task SeekAsync(TimeSpan position);
    Task StopAsync();
}

public interface IMediaPlaybackHost
{
    Task<IMediaPlayback> OpenAudioAsync(byte[] bytes, string fileName, CancellationToken ct);
}
