using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Yinwyr.Views;

namespace Yinwyr.Android;

// Keeps call capture and playback allowed while the app is backgrounded.
// Notification content stays generic so the lock screen never shows a name.
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeMicrophone)]
public sealed class AndroidCallService : Service
{
    internal const string ActionSetMuted = "yinwyr.call.service.set_muted";
    internal const string MutedExtra = "yinwyr.call.muted";
    private bool muted;
    private bool foreground;

    public override void OnCreate()
    {
        base.OnCreate();
        AndroidNotificationPresenter.EnsureChannels(this);
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        AndroidNotificationPresenter.EnsureChannels(this);
        if (intent?.Action == ActionSetMuted)
            muted = intent.GetBooleanExtra(MutedExtra, false);
        Notification notification = BuildCallNotification();
        if (!foreground)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(34))
                StartForeground(AndroidNotificationPresenter.CallNotificationId, notification, ForegroundService.TypeMicrophone);
            else
                StartForeground(AndroidNotificationPresenter.CallNotificationId, notification);
            foreground = true;
        }
        else if (intent?.Action == ActionSetMuted)
        {
            var manager = (NotificationManager)GetSystemService(NotificationService)!;
            manager.Notify(AndroidNotificationPresenter.CallNotificationId, notification);
        }
        return StartCommandResult.NotSticky;
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnDestroy()
    {
        foreground = false;
        StopForeground(StopForegroundFlags.Remove);
        base.OnDestroy();
    }

    internal Notification BuildCallNotification()
    {
        var publicVersion = new Notification.Builder(this, AndroidNotificationPresenter.CallChannel)
            .SetSmallIcon(Resource.Drawable.ic_stat_yinwyr)
            .SetContentTitle("YINWYR")
            .SetContentText("Call in progress")
            .Build();
        var builder = new Notification.Builder(this, AndroidNotificationPresenter.CallChannel)
            .SetSmallIcon(Resource.Drawable.ic_stat_yinwyr)
            .SetContentTitle("YINWYR")
            .SetContentText("Call in progress")
            .SetOngoing(true)
            .SetOnlyAlertOnce(true)
            .SetShowWhen(false)
            .SetCategory(Notification.CategoryService)
            .SetVisibility(NotificationVisibility.Private)
            .SetPublicVersion(publicVersion)
            .SetForegroundServiceBehavior((int)NotificationForegroundService.Immediate)
            .SetContentIntent(AndroidNotificationPresenter.CreateOpenAppIntent(this, null));
        builder.AddAction(AndroidNotificationPresenter.CreateCallAction(this, muted ? "Unmute" : "Mute",
            CallNotificationActions.ToggleMute, null, 1706, openApp: false));
        builder.AddAction(AndroidNotificationPresenter.CreateCallAction(this, "End call",
            CallNotificationActions.End, null, 1707, openApp: false));
        return builder.Build();
    }
}