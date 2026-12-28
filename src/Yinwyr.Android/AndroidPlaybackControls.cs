using Android.App;
using Android.Content;
using Android.Media;
using Android.Media.Session;
using Android.OS;

namespace Yinwyr.Android;

internal interface IAndroidPlaybackController
{
    bool IsPlaying { get; }
    long PositionMilliseconds { get; }
    long DurationMilliseconds { get; }
    void PlaybackPlay();
    void PlaybackPause();
    void PlaybackSeek(long positionMilliseconds);
}

// Keeps Android's system media controls (lock screen, quick settings and media panel)
// attached to the in-memory audio session without exposing the decrypted file.
internal sealed class AndroidPlaybackControls : IDisposable
{
    private static AndroidPlaybackControls? active;
    private readonly Context context;
    private readonly NotificationManager manager;
    private readonly MediaSession session;
    private readonly IAndroidPlaybackController owner;
    private readonly string title;
    private bool disposed;

    public AndroidPlaybackControls(Context context, string title, IAndroidPlaybackController owner)
    {
        this.context = context;
        this.title = title;
        this.owner = owner;
        manager = (NotificationManager)context.GetSystemService(Context.NotificationService)!;
        session = new MediaSession(context, "yinwyr-playback");
        try
        {
            AndroidNotificationPresenter.EnsureChannels(context);
            // Attachment loading completes on a worker thread. MediaSession needs a looper for callbacks.
            using var handler = new Handler(Looper.MainLooper ?? throw new InvalidOperationException("Main looper unavailable."));
            session.SetCallback(new SessionCallback(this), handler);
            session.Active = true;
            Update(owner.IsPlaying, owner.PositionMilliseconds);
            Interlocked.Exchange(ref active, this);
        }
        catch
        {
            session.Release();
            session.Dispose();
            throw;
        }
    }

    public void Update(bool playing, long positionMilliseconds)
    {
        if (disposed) return;
        bool hidden = AndroidNotificationPresenter.IsContentHidden;
        string displayTitle = hidden ? "YINWYR" : title;
        using var metadataBuilder = new MediaMetadata.Builder();
        metadataBuilder.PutString(MediaMetadata.MetadataKeyTitle, displayTitle);
        if (!hidden) metadataBuilder.PutLong(MediaMetadata.MetadataKeyDuration, owner.DurationMilliseconds);
        using var metadata = metadataBuilder.Build() ?? throw new InvalidOperationException("Media metadata is unavailable.");
        session.SetMetadata(metadata);

        long position = Math.Max(0, positionMilliseconds);
        var stateBuilder = new PlaybackState.Builder();
        if (stateBuilder is null) throw new InvalidOperationException("Playback state is unavailable.");
        stateBuilder.SetActions(PlaybackState.ActionPlay | PlaybackState.ActionPause | PlaybackState.ActionSeekTo);
        stateBuilder.SetState(playing ? PlaybackStateCode.Playing : PlaybackStateCode.Paused, position, playing ? 1f : 0f);
        var state = stateBuilder.Build() ?? throw new InvalidOperationException("Playback state is unavailable.");
        session.SetPlaybackState(state);
        var toggleIntent = PendingIntent.GetBroadcast(context, 9001,
            new Intent(context, typeof(AndroidMediaActionReceiver)).SetAction(AndroidMediaActionReceiver.ActionToggle),
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!;
        int toggleIcon = playing ? Resource.Drawable.ic_media_pause : Resource.Drawable.ic_media_play;
        var style = new Notification.MediaStyle();
        if (style is null) throw new InvalidOperationException("Media notification style is unavailable.");
        style.SetMediaSession(session.SessionToken);
        style.SetShowActionsInCompactView(0);
        var toggleDrawable = global::Android.Graphics.Drawables.Icon.CreateWithResource(context, toggleIcon)
            ?? throw new InvalidOperationException("Playback icon is unavailable.");
        var toggleAction = new Notification.Action.Builder(toggleDrawable, playing ? "Pause" : "Play", toggleIntent)
            .Build() ?? throw new InvalidOperationException("Playback action is unavailable.");
        var publicVersion = new Notification.Builder(context, AndroidNotificationPresenter.MediaPlaybackChannel)
            .SetSmallIcon(Resource.Drawable.ic_stat_yinwyr)
            .SetColor(AndroidNotificationPresenter.AccentColor)
            .SetLargeIcon(AndroidNotificationPresenter.LargeIcon(context))
            .SetContentTitle("YINWYR")
            .SetContentText(playing ? "Playing" : "Paused")
            .Build();
        var notificationBuilder = new Notification.Builder(context, AndroidNotificationPresenter.MediaPlaybackChannel)
            .SetSmallIcon(Resource.Drawable.ic_stat_yinwyr)
            .SetColor(AndroidNotificationPresenter.AccentColor)
            .SetLargeIcon(AndroidNotificationPresenter.LargeIcon(context))
            .SetContentTitle(displayTitle)
            .SetContentText(playing ? "Playing" : "Paused")
            .SetContentIntent(AndroidNotificationPresenter.CreateOpenAppIntent(context, null))
            .SetVisibility(NotificationVisibility.Private)
            .SetPublicVersion(publicVersion)
            .SetOnlyAlertOnce(true)
            .SetShowWhen(false)
            .SetOngoing(playing)
            .SetStyle(style)
            .AddAction(toggleAction);
        var notification = notificationBuilder.Build()
            ?? throw new InvalidOperationException("Media notification is unavailable.");
        manager.Notify(AndroidNotificationPresenter.MediaNotificationId, notification);
    }

    internal static void RefreshPrivacyState()
    {
        var current = Volatile.Read(ref active);
        if (current is null || current.disposed) return;
        current.Update(current.owner.IsPlaying, current.owner.PositionMilliseconds);
    }

    public static void HandleAction(string? action)
    {
        var current = Volatile.Read(ref active);
        if (current is null || current.disposed || action != AndroidMediaActionReceiver.ActionToggle) return;
        if (current.owner.IsPlaying) current.owner.PlaybackPause();
        else current.owner.PlaybackPlay();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Interlocked.CompareExchange(ref active, null, this);
        manager.Cancel(AndroidNotificationPresenter.MediaNotificationId);
        session.Active = false;
        session.Release();
        session.Dispose();
    }

    private sealed class SessionCallback(AndroidPlaybackControls controls) : MediaSession.Callback
    {
        public override void OnPlay() => controls.owner.PlaybackPlay();
        public override void OnPause() => controls.owner.PlaybackPause();
        public override void OnStop() => controls.owner.PlaybackPause();
        public override void OnSeekTo(long pos) => controls.owner.PlaybackSeek(pos);
    }
}

[BroadcastReceiver(Exported = false)]
public sealed class AndroidMediaActionReceiver : BroadcastReceiver
{
    internal const string ActionToggle = "com.darkorbitweaver.yinwyr.action.TOGGLE_PLAYBACK";

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (intent?.Action == ActionToggle) AndroidPlaybackControls.HandleAction(intent.Action);
    }
}
