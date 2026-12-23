using Android.Content;
using Android.Media;
using Android.Runtime;
using System.Security.Cryptography;
using Yinwyr.Core.Media;
using Yinwyr.Core.Platform;

namespace Yinwyr.Android;

internal sealed class AndroidMediaPlaybackHost : IMediaPlaybackHost
{
    private readonly Context context;

    public AndroidMediaPlaybackHost(Context context)
    {
        this.context = context;
    }

    public async Task<IMediaPlayback> OpenAudioAsync(byte[] bytes, string fileName, CancellationToken ct)
    {
        if (bytes.Length == 0) throw new InvalidDataException("The audio attachment is empty.");
        ct.ThrowIfCancellationRequested();
        AttachmentMediaBudget.ValidateAudio(bytes, fileName, ct);
        var source = new MemoryMediaDataSource(bytes);
        MediaPlayer? player = null;
        var prepared = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var preparedListener = new PreparedListener(prepared);
        var errorListener = new ErrorListener(prepared);
        try
        {
            player = new MediaPlayer();
            using var attributesBuilder = new AudioAttributes.Builder();
            attributesBuilder.SetUsage(AudioUsageKind.Media);
            attributesBuilder.SetContentType(AudioContentType.Music);
            using var attributes = attributesBuilder.Build() ?? throw new InvalidOperationException("Audio attributes unavailable.");
            player.SetAudioAttributes(attributes);
            player.SetDataSource(source);
            player.SetOnPreparedListener(preparedListener);
            player.SetOnErrorListener(errorListener);
            player.PrepareAsync();
            try
            {
                await prepared.Task.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                throw new IOException("The audio file did not open in time.", ex);
            }
            var completed = new CompletionListener();
            AndroidMediaPlayback playback;
            try
            {
                playback = new AndroidMediaPlayback(context, player, attributes, source, preparedListener, errorListener, completed, fileName);
            }
            catch (Java.Lang.RuntimeException ex)
            {
                completed.Dispose();
                throw new IOException("The Android media session could not open.", ex);
            }
            player = null;
            source = null!;
            return playback;
        }
        catch
        {
            player?.Release();
            player?.Dispose();
            source?.Close();
            source?.Dispose();
            preparedListener.Dispose();
            errorListener.Dispose();
            throw;
        }
    }

    private sealed class PreparedListener(TaskCompletionSource<bool> prepared) : Java.Lang.Object, MediaPlayer.IOnPreparedListener
    {
        public void OnPrepared(MediaPlayer? player) => prepared.TrySetResult(true);
    }

    private sealed class ErrorListener(TaskCompletionSource<bool> prepared) : Java.Lang.Object, MediaPlayer.IOnErrorListener
    {
        public Action? Failed;
        public bool OnError(MediaPlayer? player, MediaError what, int extra)
        {
            if (!prepared.TrySetException(new InvalidDataException("The audio file could not be decoded."))) Failed?.Invoke();
            return true;
        }
    }

    private sealed class CompletionListener : Java.Lang.Object, MediaPlayer.IOnCompletionListener
    {
        public Action? Completed;
        public void OnCompletion(MediaPlayer? player) => Completed?.Invoke();
    }

    private sealed class AndroidMediaPlayback : IMediaPlayback, IAndroidPlaybackController
    {
        private readonly MediaPlayer player;
        private readonly MemoryMediaDataSource source;
        private readonly PreparedListener preparedListener;
        private readonly ErrorListener errorListener;
        private readonly CompletionListener completedListener;
        private readonly AndroidPlaybackControls controls;
        private readonly AndroidPlaybackSound sound;
        private double volume = 1;
        private double playbackRate = 1;
        private bool failed;
        private bool disposed;

        public event Action? StateChanged;
        public event Action? PlaybackEnded;
        public string FileName { get; }

        public AndroidMediaPlayback(Context context, MediaPlayer player, AudioAttributes attributes, MemoryMediaDataSource source,
            PreparedListener preparedListener, ErrorListener errorListener, CompletionListener completedListener,
            string fileName)
        {
            this.player = player;
            this.source = source;
            this.preparedListener = preparedListener;
            this.errorListener = errorListener;
            this.completedListener = completedListener;
            FileName = fileName;
            sound = new AndroidPlaybackSound(context, AudioFocus.Gain, attributes, PlaybackPause);
            controls = new AndroidPlaybackControls(context,
                Path.GetFileNameWithoutExtension(fileName) is { Length: > 0 } title ? title : fileName, this);
            errorListener.Failed = OnFailed;
            completedListener.Completed = () =>
            {
                sound.Release();
                controls.Update(false, DurationMilliseconds);
                PlaybackEnded?.Invoke();
                StateChanged?.Invoke();
            };
            player.SetOnCompletionListener(completedListener);
        }

        public TimeSpan Position => TimeSpan.FromMilliseconds(PositionMilliseconds);
        public TimeSpan Duration => TimeSpan.FromMilliseconds(DurationMilliseconds);
        public bool IsPlaying => Read(() => player.IsPlaying);
        public long PositionMilliseconds => Read(() => Math.Max(0, player.CurrentPosition));
        public long DurationMilliseconds => Read(() => Math.Max(0, player.Duration));
        public double Volume
        {
            get => volume;
            set
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                volume = Math.Clamp(value, 0, 1);
                Control(() => player.SetVolume((float)volume, (float)volume));
            }
        }
        public double PlaybackRate
        {
            get => playbackRate;
            set
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                playbackRate = Math.Clamp(value, 0.5, 2);
                Control(() =>
                {
                    var parameters = player.PlaybackParams ?? new PlaybackParams();
                    parameters.SetSpeed((float)playbackRate);
                    player.PlaybackParams = parameters;
                });
            }
        }

        public Task PlayAsync()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!sound.TryHold()) throw new InvalidOperationException("Another app is using the sound.");
            Control(player.Start);
            controls.Update(true, PositionMilliseconds);
            return Task.CompletedTask;
        }

        public void Pause()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            PausePlayer();
            controls.Update(false, PositionMilliseconds);
        }

        public Task SeekAsync(TimeSpan position)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            SeekPlayer(position.TotalMilliseconds);
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            if (disposed) return Task.CompletedTask;
            PausePlayer();
            Control(() => player.SeekTo(0));
            controls.Update(false, 0);
            return Task.CompletedTask;
        }

        public void PlaybackPlay()
        {
            if (disposed || !sound.TryHold()) return;
            Notified(() =>
            {
                if (!player.IsPlaying) player.Start();
                controls.Update(true, PositionMilliseconds);
            });
        }

        public void PlaybackPause()
        {
            if (disposed) return;
            Notified(() =>
            {
                PausePlayer();
                controls.Update(false, PositionMilliseconds);
            });
        }

        public void PlaybackSeek(long positionMilliseconds)
        {
            if (disposed) return;
            Notified(() => SeekPlayer(positionMilliseconds));
        }

        private void PausePlayer()
        {
            sound.Release();
            Control(() => { if (player.IsPlaying) player.Pause(); });
        }

        private void SeekPlayer(double milliseconds) => Control(() =>
        {
            double ms = Math.Clamp(milliseconds, 0, Math.Max(0, player.Duration));
            player.SeekTo((int)ms);
            controls.Update(IsPlaying, (long)ms);
        });

        // The media bar reads these while the player can fail or close on another thread.
        private T Read<T>(Func<T> value) where T : struct
        {
            if (failed || disposed) return default;
            try { return value(); }
            catch (Exception ex) when (ex is Java.Lang.RuntimeException or ObjectDisposedException) { return default; }
        }

        private void Control(Action action)
        {
            if (failed) throw new IOException("This audio couldn't be played.");
            try { action(); }
            catch (Java.Lang.RuntimeException ex)
            {
                sound.Release();
                throw new IOException("This audio couldn't be played.", ex);
            }
        }

        // For the media notification, headset buttons and interruptions, where nobody can catch an error.
        private void Notified(Action action)
        {
            try { Control(action); }
            catch (IOException) { OnFailed(); return; }
            StateChanged?.Invoke();
        }

        private void OnFailed()
        {
            if (disposed) return;
            failed = true;
            sound.Release();
            controls.Update(false, 0);
            StateChanged?.Invoke();
        }

        public ValueTask DisposeAsync()
        {
            if (disposed) return ValueTask.CompletedTask;
            disposed = true;
            sound.Release();
            controls.Dispose();
            player.SetOnPreparedListener(null);
            player.SetOnErrorListener(null);
            player.SetOnCompletionListener(null);
            player.Reset();
            player.Release();
            player.Dispose();
            source.Close();
            source.Dispose();
            preparedListener.Dispose();
            errorListener.Dispose();
            completedListener.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

// MediaPlayer calls ReadAt from its own binder thread. Keep the peer activatable
// after close so a late native callback returns EOF instead of aborting the app.
internal sealed class MemoryMediaDataSource : MediaDataSource
{
    private readonly object gate = new();
    private byte[]? data;

    public MemoryMediaDataSource(byte[] bytes)
    {
        data = (byte[])bytes.Clone();
    }

    public MemoryMediaDataSource(IntPtr handle, JniHandleOwnership transfer) : base(handle, transfer) { }

    public override long Size
    {
        get { lock (gate) return data?.Length ?? 0; }
    }

    public override int ReadAt(long position, byte[]? buffer, int offset, int size)
    {
        lock (gate)
        {
            byte[]? source = data;
            if (source is null) return -1;
            if (buffer is null || offset < 0 || size < 0 || offset + size > buffer.Length) return -1;
            if (position >= source.Length || position < 0) return -1;
            int available = source.Length - (int)position;
            int count = Math.Min(size, available);
            Buffer.BlockCopy(source, (int)position, buffer, offset, count);
            return count;
        }
    }

    public override void Close()
    {
        lock (gate)
        {
            if (data is not null) CryptographicOperations.ZeroMemory(data);
            data = null;
        }
    }
}
