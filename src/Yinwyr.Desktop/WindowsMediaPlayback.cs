using System.Runtime.InteropServices.WindowsRuntime;
using Avalonia.Threading;
using Windows.Foundation;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using Yinwyr.Core.Media;
using Yinwyr.Core.Platform;

namespace Yinwyr.Desktop;

// In-memory Windows media playback. MediaPlayer reads the copied bytes from an
// InMemoryRandomAccessStream; no plaintext file is written to disk.
internal sealed class WindowsMediaPlaybackHost : IMediaPlaybackHost
{
    public async Task<IMediaPlayback> OpenAudioAsync(byte[] bytes, string fileName, CancellationToken ct)
    {
        if (bytes.Length == 0) throw new InvalidDataException("The audio attachment is empty.");
        ct.ThrowIfCancellationRequested();
        AttachmentMediaBudget.ValidateAudio(bytes, fileName, ct);
        var stream = new InMemoryRandomAccessStream();
        MediaSource? source = null;
        MediaPlayer? player = null;
        try
        {
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync().AsTask(ct).ConfigureAwait(false);
                await writer.FlushAsync().AsTask(ct).ConfigureAwait(false);
                writer.DetachStream();
            }
            stream.Seek(0);
            source = MediaSource.CreateFromStream(stream, MimeFor(fileName));
            player = new MediaPlayer { Source = source, AutoPlay = false };
            var opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TypedEventHandler<MediaPlayer, object> onOpened = (_, _) => opened.TrySetResult(true);
            TypedEventHandler<MediaPlayer, MediaPlayerFailedEventArgs> onFailed = (_, args) =>
                opened.TrySetException(new InvalidDataException("The audio file could not be decoded."));
            player.MediaOpened += onOpened;
            player.MediaFailed += onFailed;
            try
            {
                await opened.Task.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            }
            finally
            {
                player.Pause();
                player.MediaOpened -= onOpened;
                player.MediaFailed -= onFailed;
            }
            var playback = new WindowsMediaPlayback(player, source, stream, fileName);
            player = null;
            source = null;
            stream = null!;
            return playback;
        }
        catch
        {
            player?.Dispose();
            source?.Dispose();
            stream.Dispose();
            throw;
        }
    }

    private static string MimeFor(string fileName) =>
        Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".m4a" or ".mp4" or ".aac" => "audio/mp4",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".ogg" or ".opus" => "audio/ogg",
            ".flac" => "audio/flac",
            _ => "application/octet-stream"
        };
}

internal sealed class WindowsMediaPlayback : IMediaPlayback
{
    private readonly MediaPlayer player;
    private MediaSource? source;
    private InMemoryRandomAccessStream? stream;
    private SystemMediaTransportControls? controls;
    private double volume = 1;
    private double playbackRate = 1;
    private bool disposed;

    public event Action? StateChanged;
    public event Action? PlaybackEnded;

    public WindowsMediaPlayback(MediaPlayer player, MediaSource source, InMemoryRandomAccessStream stream, string fileName)
    {
        this.player = player;
        this.source = source;
        this.stream = stream;
        player.PlaybackSession.PlaybackStateChanged += OnPlaybackStateChanged;
        player.MediaEnded += OnMediaEnded;
        controls = player.SystemMediaTransportControls;
        if (controls is not null)
        {
            controls.IsEnabled = true;
            controls.IsPlayEnabled = true;
            controls.IsPauseEnabled = true;
            controls.IsStopEnabled = true;
            controls.IsNextEnabled = false;
            controls.IsPreviousEnabled = false;
            controls.DisplayUpdater.Type = MediaPlaybackType.Music;
            controls.DisplayUpdater.MusicProperties.Title = Path.GetFileNameWithoutExtension(fileName);
            controls.DisplayUpdater.MusicProperties.Artist = "YINWYR";
            controls.DisplayUpdater.Update();
            controls.ButtonPressed += OnTransportButtonPressed;
        }
        UpdateTransportStatus();
    }

    public TimeSpan Position => player.PlaybackSession.Position;
    public TimeSpan Duration => player.PlaybackSession.NaturalDuration;
    public bool IsPlaying => player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;
    public double Volume
    {
        get => volume;
        set
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            volume = Math.Clamp(value, 0, 1);
            player.Volume = volume;
        }
    }
    public double PlaybackRate
    {
        get => playbackRate;
        set
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            playbackRate = Math.Clamp(value, 0.5, 2);
            player.PlaybackSession.PlaybackRate = playbackRate;
        }
    }

    public Task PlayAsync()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        player.Play();
        UpdateTransportStatus();
        return Task.CompletedTask;
    }

    public void Pause()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        player.Pause();
        UpdateTransportStatus();
    }

    public Task SeekAsync(TimeSpan position)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        TimeSpan duration = Duration;
        if (position < TimeSpan.Zero) position = TimeSpan.Zero;
        if (duration > TimeSpan.Zero && position > duration) position = duration;
        player.PlaybackSession.Position = position;
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        if (disposed) return Task.CompletedTask;
        player.Pause();
        player.PlaybackSession.Position = TimeSpan.Zero;
        UpdateTransportStatus();
        return Task.CompletedTask;
    }

    private void OnPlaybackStateChanged(MediaPlaybackSession sender, object args)
    {
        UpdateTransportStatus();
        StateChanged?.Invoke();
    }

    private void OnMediaEnded(MediaPlayer sender, object args)
    {
        PlaybackEnded?.Invoke();
        StateChanged?.Invoke();
    }

    private void OnTransportButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        if (disposed) return;
        switch (args.Button)
        {
            case SystemMediaTransportControlsButton.Play: player.Play(); break;
            case SystemMediaTransportControlsButton.Pause:
            case SystemMediaTransportControlsButton.Stop: player.Pause(); break;
        }
        UpdateTransportStatus();
    }

    private void UpdateTransportStatus()
    {
        var transport = controls;
        if (transport is null || disposed) return;
        void Apply()
        {
            if (disposed) return;
            transport.PlaybackStatus = player.PlaybackSession.PlaybackState switch
            {
                MediaPlaybackState.Playing => MediaPlaybackStatus.Playing,
                MediaPlaybackState.Paused => MediaPlaybackStatus.Paused,
                _ => MediaPlaybackStatus.Stopped
            };
        }
        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        player.PlaybackSession.PlaybackStateChanged -= OnPlaybackStateChanged;
        player.MediaEnded -= OnMediaEnded;
        void Cleanup()
        {
            var transport = controls;
            controls = null;
            try
            {
                if (transport is not null)
                {
                    transport.ButtonPressed -= OnTransportButtonPressed;
                    try
                    {
                        transport.DisplayUpdater.ClearAll();
                        transport.DisplayUpdater.Update();
                    }
                    finally { transport.IsEnabled = false; }
                }
            }
            finally
            {
                player.Dispose();
                source?.Dispose();
                source = null;
                stream?.Dispose();
                stream = null;
            }
        }
        if (Dispatcher.UIThread.CheckAccess()) Cleanup();
        else await Dispatcher.UIThread.InvokeAsync(Cleanup);
    }
}
