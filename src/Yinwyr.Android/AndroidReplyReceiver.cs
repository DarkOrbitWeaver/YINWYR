using Android.App;
using Android.Content;

namespace Yinwyr.Android;

// Handles direct replies from a message notification. Runs in the app process;
// when the workspace is locked or gone there is no handler and the notification
// simply stays for the user to open normally.
[BroadcastReceiver(Exported = false)]
public sealed class AndroidReplyReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null) return;
        string? chatId = intent.GetStringExtra(AndroidNotificationPresenter.ChatExtra);
        string? text = RemoteInput.GetResultsFromIntent(intent)
            ?.GetCharSequence(AndroidNotificationPresenter.ReplyTextKey)?.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(chatId) || string.IsNullOrEmpty(text)) return;
        if (!AndroidNotificationPresenter.DeliverReply(chatId, text)) return;
        AndroidNotificationPresenter.ForgetReply(chatId);
        var manager = (NotificationManager?)context.GetSystemService(Context.NotificationService);
        manager?.Cancel(AndroidNotificationPresenter.MessageNotificationId(chatId));
    }
}
