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
    internal const string CallerExtra = "yinwyr.call.caller";
    private bool muted;
    private bool foreground;
    private string? callerName;
    private long startedAtUnixMs;

    internal static AndroidCallService? Current { get; private set; }

    public override void OnCreate()
    {
        base.OnCreate();
        Current = this;
        AndroidNotificationPresenter.EnsureChannels(this);
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        AndroidNotificationPresenter.EnsureChannels(this);
        if (intent?.Action == ActionSetMuted)
            muted = intent.GetBooleanExtra(MutedExtra, false);
        if (intent?.GetStringExtra(CallerExtra) is { Length: > 0 } caller)
            callerName = caller;
        if (startedAtUnixMs == 0) startedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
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
        if (ReferenceEquals(Current, this)) Current = null;
        foreground = false;
        StopForeground(StopForegroundFlags.Remove);
        try
        {
            var manager = (NotificationManager)GetSystemService(NotificationService)!;
            manager.Cancel(AndroidNotificationPresenter.CallNotificationId);
        }
        catch (Java.Lang.Exception) { }
        base.OnDestroy();
    }

    internal Notification BuildCallNotification()
    {
        string label = string.IsNullOrWhiteSpace(callerName) ? "YINWYR" : callerName!;
        var publicVersion = new Notification.Builder(this, AndroidNotificationPresenter.CallOngoingChannel)
            .SetSmallIcon(Resource.Drawable.ic_stat_yinwyr)
            .SetColor(AndroidNotificationPresenter.AccentColor)
            .SetLargeIcon(AndroidNotificationPresenter.LargeIcon(this))
            .SetContentTitle("YINWYR")
            .SetContentText("Call in progress")
            .SetCategory(Notification.CategoryCall)
            .Build();
        var builder = new Notification.Builder(this, AndroidNotificationPresenter.CallOngoingChannel)
            .SetSmallIcon(Resource.Drawable.ic_stat_yinwyr)
            .SetColor(AndroidNotificationPresenter.AccentColor)
            .SetLargeIcon(AndroidNotificationPresenter.LargeIcon(this))
            .SetContentTitle(label)
            .SetContentText("Call in progress")
            .SetOngoing(true)
            .SetOnlyAlertOnce(true)
            .SetShowWhen(true)
            .SetUsesChronometer(true)
            .SetWhen(startedAtUnixMs > 0 ? startedAtUnixMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            .SetCategory(Notification.CategoryCall)
            .SetVisibility(NotificationVisibility.Private)
            .SetPublicVersion(publicVersion)
            .SetForegroundServiceBehavior((int)NotificationForegroundService.Immediate)
            .SetContentIntent(AndroidNotificationPresenter.CreateCallPendingIntent(this,
                CallNotificationActions.Show, null, 1708, openApp: true));
        var personBuilder = new Person.Builder();
        personBuilder.SetName(label);
        personBuilder.SetImportant(true);
        var person = personBuilder.Build()!;
        var hangUp = AndroidNotificationPresenter.CreateCallPendingIntent(this,
            CallNotificationActions.End, null, 1707, openApp: false);
        builder.SetStyle(Notification.CallStyle.ForOngoingCall(person, hangUp));
        builder.AddPerson(person);
        builder.SetUsesChronometer(true);
        builder.SetWhen(startedAtUnixMs > 0 ? startedAtUnixMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        builder.SetShowWhen(true);
        builder.AddAction(AndroidNotificationPresenter.CreateCallAction(this, muted ? "Unmute" : "Mute",
            CallNotificationActions.ToggleMute, null, 1706, openApp: false));
        // Keep an explicit end action for launchers that collapse the CallStyle
        // hang-up control.
        builder.AddAction(AndroidNotificationPresenter.CreateCallAction(this, "End call",
            CallNotificationActions.End, null, 1709, openApp: false));
        return builder.Build();
    }
}