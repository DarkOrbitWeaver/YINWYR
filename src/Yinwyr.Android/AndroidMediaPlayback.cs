using Android.Media;
using Android.Runtime;
using System.Security.Cryptography;
using Yinwyr.Core.Platform;

namespace Yinwyr.Android;

internal sealed class AndroidMediaPlaybackHost : IMediaPlaybackHost
{
    public async Task<IMediaPlayback> OpenAudioAsync(byte[] bytes, string fileName, CancellationToken ct)
    {
        if (bytes.Length == 0) throw new InvalidDataException("The audio attachment is empty.");
        ct.ThrowIfCancellationRequested();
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
            var playback = new AndroidMediaPlayback(player, source, preparedListener, errorListener, completed, fileName);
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
            throw;
        }
    }

    private sealed class PreparedListener(TaskCompletionSource<bool> prepared) : Java.Lang.Object, MediaPlayer.IOnPreparedListener
    {
        public void OnPrepared(MediaPlayer? player) => prepared.TrySetResult(true);
    }

    private sealed class ErrorListener(TaskCompletionSource<bool> prepared) : Java.Lang.Object, MediaPlayer.IOnErrorListener
    {
        public bool OnError(MediaPlayer? player, MediaError what, int extra)
        {
            prepared.TrySetException(new InvalidDataException("The audio file could not be decoded."));
            return true;
        }
    }

    private sealed class CompletionListener : Java.Lang.Object, MediaPlayer.IOnCompletionListener
    {
        public Action? Completed;
        public void OnCompletion(MediaPlayer? player) => Completed?.Invoke();
    }

    private sealed class AndroidMediaPlayback : IMediaPlayback
    {
        private readonly MediaPlayer player;
        private readonly MemoryMediaDataSource source;
        private readonly PreparedListener preparedListener;
        private readonly ErrorListener errorListener;
        private readonly CompletionListener completedListener;
        private double volume = 1;
        private double playbackRate = 1;
        private bool disposed;

        public event Action? StateChanged;
        public event Action? PlaybackEnded;
        public string FileName { get; }

        public AndroidMediaPlayback(MediaPlayer player, MemoryMediaDataSource source,
            PreparedListener preparedListener, ErrorListener errorListener, CompletionListener completedListener,
            string fileName)
        {
            this.player = player;
            this.source = source;
            this.preparedListener = preparedListener;
            this.errorListener = errorListener;
            this.completedListener = completedListener;
            FileName = fileName;
            completedListener.Completed = () =>
            {
                PlaybackEnded?.Invoke();
                StateChanged?.Invoke();
            };
            player.SetOnCompletionListener(completedListener);
        }

        public TimeSpan Position => TimeSpan.FromMilliseconds(Math.Max(0, player.CurrentPosition));
        public TimeSpan Duration => TimeSpan.FromMilliseconds(Math.Max(0, player.Duration));
        public bool IsPlaying => !disposed && player.IsPlaying;
        public double Volume
        {
            get => volume;
            set
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                volume = Math.Clamp(value, 0, 1);
                player.SetVolume((float)volume, (float)volume);
            }
        }
        public double PlaybackRate
        {
            get => playbackRate;
            set
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                playbackRate = Math.Clamp(value, 0.5, 2);
                var parameters = player.PlaybackParams ?? new PlaybackParams();
                parameters.SetSpeed((float)playbackRate);
                player.PlaybackParams = parameters;
            }
        }

        public Task PlayAsync()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            player.Start();
            return Task.CompletedTask;
        }

        public void Pause()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (player.IsPlaying) player.Pause();
        }

        public Task SeekAsync(TimeSpan position)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            double ms = Math.Clamp(position.TotalMilliseconds, 0, Math.Max(0, player.Duration));
            player.SeekTo((int)ms);
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            if (disposed) return Task.CompletedTask;
            if (player.IsPlaying) player.Pause();
            player.SeekTo(0);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            if (disposed) return ValueTask.CompletedTask;
            disposed = true;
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
