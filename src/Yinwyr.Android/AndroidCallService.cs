using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace Yinwyr.Android;

// Keeps call capture and playback allowed while the app is backgrounded.
// Notification content stays generic so the lock screen never shows a name.
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeMicrophone)]
public sealed class AndroidCallService : Service
{
    public override void OnCreate()
    {
        base.OnCreate();
        AndroidNotificationPresenter.EnsureChannels(this);
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        AndroidNotificationPresenter.EnsureChannels(this);
        Notification notification = BuildCallNotification();
        if (OperatingSystem.IsAndroidVersionAtLeast(34))
            StartForeground(AndroidNotificationPresenter.CallNotificationId, notification, ForegroundService.TypeMicrophone);
        else
            StartForeground(AndroidNotificationPresenter.CallNotificationId, notification);
        return StartCommandResult.NotSticky;
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnDestroy()
    {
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
        return new Notification.Builder(this, AndroidNotificationPresenter.CallChannel)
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
            .SetContentIntent(AndroidNotificationPresenter.CreateOpenAppIntent(this, null))
            .Build();
    }
}
