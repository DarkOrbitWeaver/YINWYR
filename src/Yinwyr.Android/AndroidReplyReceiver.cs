using Android.App;
using Android.Content;
using Android.OS;

namespace Yinwyr.Android;

// Handles direct replies from a message notification. Runs in the app process;
// when the device or app is locked, or the workspace is gone, delivery is refused
// and the notification stays for the user to open normally. An unlocked
// backgrounded app still accepts replies.
[BroadcastReceiver(Exported = false)]
public sealed class AndroidReplyReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null || intent.Action != AndroidNotificationPresenter.ReplyAction) return;
        // A reply from a keyguard/device lock, screen-off state or PIN gate must not send.
        if (AndroidNotificationPresenter.IsContentHidden) return;
        if (context.GetSystemService(Context.KeyguardService) is not KeyguardManager keyguard ||
            keyguard.IsDeviceLocked || keyguard.IsKeyguardLocked) return;
        if (context.GetSystemService(Context.PowerService) is not PowerManager power || !power.IsInteractive) return;
        string? chatId = intent.GetStringExtra(AndroidNotificationPresenter.ChatExtra);
        string? text = RemoteInput.GetResultsFromIntent(intent)
            ?.GetCharSequence(AndroidNotificationPresenter.ReplyTextKey)?.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(chatId) || string.IsNullOrEmpty(text)) return;
        if (!AndroidNotificationPresenter.DeliverReply(chatId, text)) return;
        var manager = (NotificationManager?)context.GetSystemService(Context.NotificationService);
        manager?.Cancel(AndroidNotificationPresenter.MessageNotificationId(chatId));
    }
}
