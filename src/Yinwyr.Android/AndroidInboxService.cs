using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace Yinwyr.Android;

// Keeps the existing authenticated inbox connection alive while the app is
// backgrounded. It does not use Firebase or any third-party push provider.
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeRemoteMessaging | ForegroundService.TypeDataSync)]
public sealed class AndroidInboxService : Service
{
    public override void OnCreate()
    {
        base.OnCreate();
        AndroidNotificationPresenter.EnsureChannels(this);
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        AndroidNotificationPresenter.EnsureChannels(this);
        Notification notification = BuildConnectionNotification();
        if (OperatingSystem.IsAndroidVersionAtLeast(34))
            StartForeground(AndroidNotificationPresenter.ConnectionNotificationId, notification, ForegroundService.TypeRemoteMessaging);
        else
            StartForeground(AndroidNotificationPresenter.ConnectionNotificationId, notification, ForegroundService.TypeDataSync);
        return StartCommandResult.NotSticky;
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnDestroy()
    {
        StopForeground(StopForegroundFlags.Remove);
        base.OnDestroy();
    }

    internal Notification BuildConnectionNotification()
    {
        var publicVersion = new Notification.Builder(this, AndroidNotificationPresenter.ConnectionChannel)
            .SetSmallIcon(Resource.Drawable.ic_stat_yinwyr)
            .SetContentTitle("YINWYR")
            .SetContentText("Connected for new messages")
            .Build();
        return new Notification.Builder(this, AndroidNotificationPresenter.ConnectionChannel)
            .SetSmallIcon(Resource.Drawable.ic_stat_yinwyr)
            .SetContentTitle("YINWYR")
            .SetContentText("Connected for new messages")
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
