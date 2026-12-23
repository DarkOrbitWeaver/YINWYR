using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Media;
using Android.Views;
using Avalonia.Android;
using Avalonia.Controls;
using Avalonia.Platform;
using Yinwyr.Core.Media;
using Yinwyr.Core.Platform;
using Yinwyr.Views;

namespace Yinwyr.Android;

internal sealed class AndroidVideoPlaybackHost(MainActivity activity) : IVideoPlaybackHost
{
    public MediaLibraryThumbnail? ReadPoster(byte[] bytes)
    {
        try { AttachmentMediaBudget.ValidateVideo(bytes); }
        catch (InvalidDataException)
        {
            System.Diagnostics.Trace.TraceWarning("Video poster rejected by decoder budget.");
            return null;
        }
        using var source = new MemoryMediaDataSource(bytes);
        try
        {
            using var reader = new MediaMetadataRetriever();
            reader.SetDataSource(source);
            using var frame = reader.GetScaledFrameAtTime(0, Option.ClosestSync, 640, 640);
            return frame is null ? null : AndroidMediaLibrary.CopyThumbnail(frame);
        }
        catch (Java.Lang.Exception)
        {
            System.Diagnostics.Trace.TraceWarning("Video preview unavailable.");
            return null;
        }
        finally { source.Close(); }
    }

    public IVideoPlaybackSession Open(byte[] bytes, string fileName, CancellationToken ct)
    {
        if (bytes.Length == 0) throw new InvalidDataException("The video attachment is empty.");
        ct.ThrowIfCancellationRequested();
        AttachmentMediaBudget.ValidateVideo(bytes, fileName, ct);
        if (global::Android.OS.Looper.MyLooper() != global::Android.OS.Looper.MainLooper)
            throw new InvalidOperationException("Video playback must open on the UI thread.");
        return new AndroidVideoSession(activity, bytes);
    }
}

internal sealed class AndroidVideoSurfaceView : NativeControlHost
{
    private readonly global::Android.Widget.FrameLayout container;
    private readonly float density;
    private bool touching;
    private bool dragging;
    private double downX, downY;
    public event Action<double, double>? DragMoved;
    public event Action<double, double>? DragEnded;
    public event Action<double, double>? GestureTapped;

    public void SetPlaybackState(bool ready, bool playing)
    {
        container.Enabled = ready;
        container.ContentDescription = playing ? "Pause video" : "Play video";
    }

    public event Action<SurfaceTexture>? SurfaceAvailable;
    public event Action? SurfaceDestroyed;

    public AndroidVideoSurfaceView(Context context)
    {
        density = context.Resources?.DisplayMetrics?.Density ?? 1f;
        container = new GestureFrameLayout(context, OnTouch);
        var view = new TextureView(context);
        container.AddView(view, new global::Android.Widget.FrameLayout.LayoutParams(
            global::Android.Views.ViewGroup.LayoutParams.MatchParent,
            global::Android.Views.ViewGroup.LayoutParams.MatchParent));
        SetPlaybackState(false, false);
        view.SurfaceTextureListener = new SurfaceListener(this);
    }

    private void OnTouch(MotionEvent motion)
    {
        double x = motion.GetX() / density, y = motion.GetY() / density;
        switch (motion.ActionMasked)
        {
            case MotionEventActions.Down:
                touching = true;
                dragging = false;
                downX = x;
                downY = y;
                break;
            case MotionEventActions.Move:
                if (!touching) return;
                double dx = x - downX, dy = y - downY;
                if (!dragging && Math.Abs(dx) > 8 && Math.Abs(dx) > Math.Abs(dy)) dragging = true;
                if (!dragging && dy > 8 && dy > Math.Abs(dx)) dragging = true;
                if (dragging) DragMoved?.Invoke(dx, dy);
                break;
            case MotionEventActions.Up:
                if (!touching) return;
                touching = false;
                double upX = x - downX, upY = y - downY;
                if (dragging) DragEnded?.Invoke(upX, upY);
                else GestureTapped?.Invoke(x, y);
                dragging = false;
                break;
            case MotionEventActions.Cancel:
                if (touching && dragging) DragEnded?.Invoke(0, 0);
                touching = dragging = false;
                break;
        }
    }

    private sealed class GestureFrameLayout(Context context, Action<MotionEvent> handler) : global::Android.Widget.FrameLayout(context)
    {
        public override bool DispatchTouchEvent(MotionEvent? ev)
        {
            if (ev is not null) handler(ev);
            return true;
        }
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent) =>
        new AndroidViewControlHandle(container);

    private sealed class SurfaceListener(AndroidVideoSurfaceView owner) : Java.Lang.Object, TextureView.ISurfaceTextureListener
    {
        public void OnSurfaceTextureAvailable(SurfaceTexture? surface, int width, int height)
        {
            if (surface is not null) owner.SurfaceAvailable?.Invoke(surface);
        }

        public bool OnSurfaceTextureDestroyed(SurfaceTexture? surface)
        {
            owner.SurfaceDestroyed?.Invoke();
            return true;
        }

        public void OnSurfaceTextureSizeChanged(SurfaceTexture? surface, int width, int height) { }
        public void OnSurfaceTextureUpdated(SurfaceTexture? surface) { }
    }
}

internal sealed class AndroidVideoSession : IVideoPlaybackSession, IVideoGestureSource
{
    private readonly MainActivity activity;
    private readonly MemoryMediaDataSource source;
    private readonly AndroidVideoSurfaceView surface;
    private MediaPlayer? player;
    private AndroidPlaybackSound? sound;
    private Surface? nativeSurface;
    private PreparedListener? preparedListener;
    private ErrorListener? errorListener;
    private CompletionListener? completionListener;
    private VideoSizeListener? sizeListener;
    private bool disposed;
    private bool ready;
    private bool resumeAfterSurface;
    private string? error;
    private int videoWidth;
    private int videoHeight;

    public AndroidVideoSession(MainActivity activity, byte[] bytes)
    {
        this.activity = activity;
        source = new MemoryMediaDataSource(bytes);
        surface = new AndroidVideoSurfaceView(activity);
        surface.SurfaceAvailable += OnSurfaceAvailable;
        surface.SurfaceDestroyed += OnSurfaceDestroyed;
    }

    public Control View => surface;
    public bool IsReady => ready && !disposed;
    public string? Error => error;
    public int VideoWidth => videoWidth;
    public int VideoHeight => videoHeight;
    public TimeSpan Position => TimeSpan.FromMilliseconds(CurrentPositionMilliseconds());
    public TimeSpan Duration => TimeSpan.FromMilliseconds(DurationMilliseconds());
    public bool IsPlaying => IsReady && player is not null && SafeIsPlaying(player);
    public event Action? ToggleRequested
    {
        add { }
        remove { }
    }

    public event Action<double, double>? DragMoved
    {
        add => surface.DragMoved += value;
        remove => surface.DragMoved -= value;
    }

    public event Action<double, double>? DragEnded
    {
        add => surface.DragEnded += value;
        remove => surface.DragEnded -= value;
    }

    public event Action<double, double>? Tapped
    {
        add => surface.GestureTapped += value;
        remove => surface.GestureTapped -= value;
    }

    public event Action? StateChanged;

    private void NotifyState()
    {
        surface.SetPlaybackState(IsReady, IsReady && IsPlaying);
        StateChanged?.Invoke();
    }

    private int CurrentPositionMilliseconds()
    {
        if (!IsReady || player is null) return 0;
        try { return Math.Max(0, player.CurrentPosition); }
        catch (Java.Lang.IllegalStateException) { return 0; }
    }

    private int DurationMilliseconds()
    {
        if (!IsReady || player is null) return 0;
        try { return Math.Max(0, player.Duration); }
        catch (Java.Lang.IllegalStateException) { return 0; }
    }

    private static bool SafeIsPlaying(MediaPlayer mediaPlayer)
    {
        try { return mediaPlayer.IsPlaying; }
        catch (Java.Lang.IllegalStateException) { return false; }
    }

    private void OnSurfaceAvailable(SurfaceTexture texture)
    {
        if (disposed) return;
        if (player is null)
        {
            StartPlayer(texture);
            return;
        }
        AttachSurface(texture);
        if (resumeAfterSurface)
        {
            resumeAfterSurface = false;
            try { if (sound?.TryHold() == true) player.Start(); }
            catch (Java.Lang.IllegalStateException) { Fail("This video couldn't be played."); return; }
        }
        NotifyState();
    }

    private void OnSurfaceDestroyed()
    {
        if (disposed || player is null) return;
        resumeAfterSurface = ready && SafeIsPlaying(player);
        try
        {
            if (resumeAfterSurface) player.Pause();
            sound?.Release();
            player.SetSurface(null);
        }
        catch (Java.Lang.IllegalStateException)
        {
            Fail("The video surface was lost.");
            return;
        }
        nativeSurface?.Release();
        nativeSurface?.Dispose();
        nativeSurface = null;
    }

    private void StartPlayer(SurfaceTexture texture)
    {
        try
        {
            var mediaPlayer = new MediaPlayer();
            player = mediaPlayer;
            using var attributesBuilder = new AudioAttributes.Builder();
            attributesBuilder.SetUsage(AudioUsageKind.Media);
            attributesBuilder.SetContentType(AudioContentType.Movie);
            using var attributes = attributesBuilder.Build()
                ?? throw new InvalidOperationException("Audio attributes unavailable.");
            mediaPlayer.SetAudioAttributes(attributes);
            sound = new AndroidPlaybackSound(activity, AudioFocus.Gain, attributes, Pause);
            mediaPlayer.SetDataSource(source);
            AttachSurface(texture);
            preparedListener = new PreparedListener(this);
            errorListener = new ErrorListener(this);
            completionListener = new CompletionListener(this);
            sizeListener = new VideoSizeListener(this);
            mediaPlayer.SetOnPreparedListener(preparedListener);
            mediaPlayer.SetOnErrorListener(errorListener);
            mediaPlayer.SetOnCompletionListener(completionListener);
            mediaPlayer.SetOnVideoSizeChangedListener(sizeListener);
            mediaPlayer.PrepareAsync();
        }
        catch (Java.Lang.Exception)
        {
            Fail("This video couldn't be played.");
        }
    }

    private void AttachSurface(SurfaceTexture texture)
    {
        nativeSurface?.Release();
        nativeSurface?.Dispose();
        nativeSurface = new Surface(texture);
        player?.SetSurface(nativeSurface);
    }

    internal void OnPrepared()
    {
        if (disposed || player is null) return;
        ready = true;
        videoWidth = player.VideoWidth;
        videoHeight = player.VideoHeight;
        try { player.SeekTo(0); }
        catch (Java.Lang.IllegalStateException) { Fail("This video couldn't be previewed."); return; }
        NotifyState();
    }

    internal void OnCompletion()
    {
        if (disposed) return;
        sound?.Release();
        NotifyState();
    }

    internal void OnVideoSizeChanged(int width, int height)
    {
        if (disposed || width <= 0 || height <= 0) return;
        videoWidth = width;
        videoHeight = height;
        NotifyState();
    }

    internal void Fail(string message)
    {
        if (disposed) return;
        error = message;
        ready = false;
        ReleasePlayer();
        NotifyState();
    }

    public Task PlayAsync()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (error is not null || !ready || player is null || sound is null) throw new InvalidOperationException("The video isn't ready.");
        if (!sound.TryHold()) throw new InvalidOperationException("Another app is using the sound.");
        try
        {
            int duration = player.Duration;
            if (duration > 0 && player.CurrentPosition >= duration - 250) player.SeekTo(0);
            player.Start();
        }
        catch (Java.Lang.Exception ex)
        {
            throw new IOException("The video couldn't play.", ex);
        }
        NotifyState();
        return Task.CompletedTask;
    }

    public void Pause()
    {
        resumeAfterSurface = false;
        if (disposed || player is null) return;
        try
        {
            if (ready && player.IsPlaying) player.Pause();
            sound?.Release();
        }
        catch (Java.Lang.IllegalStateException)
        {
            Fail("The video couldn't be paused.");
            return;
        }
        NotifyState();
    }

    public Task SeekAsync(TimeSpan position)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (player is null) throw new InvalidOperationException("The video isn't ready.");
        try
        {
            int duration = Math.Max(0, player.Duration);
            int target = (int)Math.Clamp(position.TotalMilliseconds, 0, duration);
            player.SeekTo(target);
        }
        catch (Java.Lang.Exception ex)
        {
            throw new IOException("The video couldn't seek.", ex);
        }
        NotifyState();
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        if (disposed) return ValueTask.CompletedTask;
        disposed = true;
        void Cleanup()
        {
            surface.SurfaceAvailable -= OnSurfaceAvailable;
            surface.SurfaceDestroyed -= OnSurfaceDestroyed;
            try { ReleasePlayer(); }
            finally
            {
                source.Close();
                source.Dispose();
            }
        }
        if (global::Android.OS.Looper.MyLooper() == global::Android.OS.Looper.MainLooper)
        {
            Cleanup();
            return ValueTask.CompletedTask;
        }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        activity.RunOnUiThread(() =>
        {
            try { Cleanup(); completion.SetResult(); }
            catch (Exception ex) { completion.SetException(ex); }
        });
        return new ValueTask(completion.Task);
    }

    private void ReleasePlayer()
    {
        resumeAfterSurface = false;
        sound?.Release();
        sound = null;
        var mediaPlayer = player;
        player = null;
        if (mediaPlayer is not null)
        {
            try
            {
                mediaPlayer.SetSurface(null);
                mediaPlayer.SetOnPreparedListener(null);
                mediaPlayer.SetOnErrorListener(null);
                mediaPlayer.SetOnCompletionListener(null);
                mediaPlayer.SetOnVideoSizeChangedListener(null);
            }
            catch (Java.Lang.Exception)
            {
                System.Diagnostics.Trace.TraceWarning("Couldn't detach video playback callbacks.");
            }
            finally
            {
                mediaPlayer.Release();
                mediaPlayer.Dispose();
            }
        }
        nativeSurface?.Release();
        nativeSurface?.Dispose();
        nativeSurface = null;
        preparedListener?.Dispose();
        preparedListener = null;
        errorListener?.Dispose();
        errorListener = null;
        completionListener?.Dispose();
        completionListener = null;
        sizeListener?.Dispose();
        sizeListener = null;
    }

    private sealed class PreparedListener(AndroidVideoSession session) : Java.Lang.Object, MediaPlayer.IOnPreparedListener
    {
        public void OnPrepared(MediaPlayer? mediaPlayer) => session.OnPrepared();
    }

    private sealed class ErrorListener(AndroidVideoSession session) : Java.Lang.Object, MediaPlayer.IOnErrorListener
    {
        public bool OnError(MediaPlayer? mediaPlayer, MediaError what, int extra)
        {
            session.Fail("This video couldn't be played.");
            return true;
        }
    }

    private sealed class CompletionListener(AndroidVideoSession session) : Java.Lang.Object, MediaPlayer.IOnCompletionListener
    {
        public void OnCompletion(MediaPlayer? mediaPlayer) => session.OnCompletion();
    }

    private sealed class VideoSizeListener(AndroidVideoSession session) : Java.Lang.Object, MediaPlayer.IOnVideoSizeChangedListener
    {
        public void OnVideoSizeChanged(MediaPlayer? mediaPlayer, int width, int height) =>
            session.OnVideoSizeChanged(width, height);
    }
}
