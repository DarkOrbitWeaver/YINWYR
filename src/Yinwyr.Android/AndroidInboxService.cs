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
    internal static AndroidInboxService? Current { get; private set; }
    private bool showingCallNotification;

    public override void OnCreate()
    {
        base.OnCreate();
        Current = this;
        AndroidNotificationPresenter.EnsureChannels(this);
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        AndroidNotificationPresenter.EnsureChannels(this);
        // A ringing call keeps the foreground notification until it is answered or ends.
        if (showingCallNotification) return StartCommandResult.NotSticky;
        StartForegroundNotification(AndroidNotificationPresenter.ConnectionNotificationId, BuildConnectionNotification());
        return StartCommandResult.NotSticky;
    }

    internal bool ShowIncomingCallNotification(Notification notification)
    {
        try
        {
            StartForegroundNotification(AndroidNotificationPresenter.IncomingCallNotificationId, notification);
            showingCallNotification = true;
            return true;
        }
        catch (Java.Lang.Exception ex)
        {
            global::Android.Util.Log.Warn("Yinwyr", "Incoming call notification could not be shown: " + ex.GetType().Name);
            return false;
        }
    }

    internal void RestoreConnectionNotification()
    {
        if (!showingCallNotification) return;
        showingCallNotification = false;
        try
        {
            StartForegroundNotification(AndroidNotificationPresenter.ConnectionNotificationId, BuildConnectionNotification());
        }
        catch (Java.Lang.Exception ex)
        {
            global::Android.Util.Log.Warn("Yinwyr", "Connection notification could not be restored: " + ex.GetType().Name);
        }
    }

    private void StartForegroundNotification(int id, Notification notification)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(34))
            StartForeground(id, notification, ForegroundService.TypeRemoteMessaging);
        else
            StartForeground(id, notification);
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnDestroy()
    {
        if (ReferenceEquals(Current, this)) Current = null;
        showingCallNotification = false;
        StopForeground(StopForegroundFlags.Remove);
        base.OnDestroy();
    }

    internal Notification BuildConnectionNotification()
    {
        var publicVersion = new Notification.Builder(this, AndroidNotificationPresenter.ConnectionChannel)
            .SetSmallIcon(Resource.Drawable.ic_stat_yinwyr)
            .SetColor(AndroidNotificationPresenter.AccentColor)
            .SetLargeIcon(AndroidNotificationPresenter.LargeIcon(this))
            .SetContentTitle("YINWYR")
            .SetContentText("Ready for new messages")
            .Build();
        return new Notification.Builder(this, AndroidNotificationPresenter.ConnectionChannel)
            .SetSmallIcon(Resource.Drawable.ic_stat_yinwyr)
            .SetColor(AndroidNotificationPresenter.AccentColor)
            .SetLargeIcon(AndroidNotificationPresenter.LargeIcon(this))
            .SetContentTitle("YINWYR")
            .SetContentText("Ready for new messages")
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
