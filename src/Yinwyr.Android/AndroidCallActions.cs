using Android.App;
using Android.Content;
using System.Threading;
using Yinwyr.Views;

namespace Yinwyr.Android;

// Notification actions run in the app process and route to the live AccountHost.
// There is no Firebase service or third-party push path.
[BroadcastReceiver(Exported = false)]
public sealed class AndroidCallActionReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent?.Action is not { Length: > 0 } action) return;
        string? chatId = intent.GetStringExtra(AndroidNotificationPresenter.ChatExtra);
        string? callToken = intent.GetStringExtra(AndroidNotificationPresenter.CallTokenExtra);
        AndroidCallActions.Dispatch(context, action, chatId, callToken);
    }
}

internal static class AndroidCallActions
{
    private static MainActivity? owner;

    internal static void Attach(MainActivity activity) => Volatile.Write(ref owner, activity);

    internal static void Detach(MainActivity activity)
    {
        if (ReferenceEquals(Volatile.Read(ref owner), activity)) Volatile.Write(ref owner, null);
    }

    internal static bool IsCallAction(string? action) =>
        action is CallNotificationActions.Accept or CallNotificationActions.Decline or
            CallNotificationActions.ToggleMute or CallNotificationActions.End or CallNotificationActions.Show;

    internal static void Dispatch(Context context, string action, string? chatId, string? callToken = null)
    {
        MainActivity? activity = Volatile.Read(ref owner);
        if (activity is not null)
        {
            activity.HandleCallActionFromPlatform(action, chatId, callToken);
            return;
        }
        // The activity normally owns the live call. If it was destroyed while the
        // foreground service remained, route the notification action back into it.
        if (action is CallNotificationActions.Accept or CallNotificationActions.Decline or
            CallNotificationActions.Show or CallNotificationActions.End or CallNotificationActions.ToggleMute)
            MainActivity.OpenCallAction(context, action, chatId, callToken);
    }
}