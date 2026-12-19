using Android.App;
using Android.Content;
using Android.Media;
using Android.OS;
using Yinwyr.Views;

namespace Yinwyr.Android;

// Local Android notifications. There is no Firebase or third-party push sender.
internal sealed class AndroidNotificationPresenter : INotificationPresenter
{
    internal const string ConnectionChannel = "yinwyr_connection";
    internal const string CallChannel = "yinwyr_call";
    internal const int CallNotificationId = 1702;
    internal const int IncomingCallNotificationId = 1703;
    internal const string ChatExtra = "yinwyr.chat_id";
    internal const int ConnectionNotificationId = 1701;
    private const string QuietChannel = "yinwyr_messages_v2_quiet";
    private const string SilentChannel = "yinwyr_messages_v2_silent";
    private const string LegacyQuietChannel = "yinwyr_messages_quiet";
    private const string LegacySilentChannel = "yinwyr_messages_silent";
    private const int GenericNotificationId = 2100;
    private readonly Context context;
    private readonly NotificationManager manager;
    private readonly HashSet<int> shown = [];
    private readonly object gate = new();

    public AndroidNotificationPresenter(Context context)
    {
        this.context = context;
        manager = (NotificationManager)context.GetSystemService(Context.NotificationService)!;
        EnsureChannels(context);
    }

    internal static void EnsureChannels(Context context)
    {
        var manager = (NotificationManager)context.GetSystemService(Context.NotificationService)!;

        var connection = new NotificationChannel(ConnectionChannel, "Background connection", NotificationImportance.Low)
        {
            Description = "Keeps YINWYR connected for new messages."
        };
        connection.SetSound(null, null);
        connection.EnableVibration(false);
        connection.SetShowBadge(false);
        connection.LockscreenVisibility = NotificationVisibility.Private;
        manager.CreateNotificationChannel(connection);

        var call = new NotificationChannel(CallChannel, "Calls", NotificationImportance.Low)
        {
            Description = "Shows while a call is active."
        };
        call.SetSound(null, null);
        call.EnableVibration(false);
        call.SetShowBadge(false);
        call.LockscreenVisibility = NotificationVisibility.Private;
        manager.CreateNotificationChannel(call);

        // High importance is what lets Android show a heads-up banner. New
        // channel IDs are used because an installed channel cannot be raised.
        manager.DeleteNotificationChannel(LegacyQuietChannel);
        manager.DeleteNotificationChannel(LegacySilentChannel);

        var quietUri = global::Android.Net.Uri.Parse("android.resource://" + context.PackageName + "/" + Resource.Raw.notification_chime);
        var attributesBuilder = new AudioAttributes.Builder()!;
        attributesBuilder.SetUsage(AudioUsageKind.Notification);
        attributesBuilder.SetContentType(AudioContentType.Sonification);
        var attributes = attributesBuilder.Build()!;
        var quiet = new NotificationChannel(QuietChannel, "Messages", NotificationImportance.High)
        {
            Description = "New message alerts with the quiet YINWYR chime."
        };
        quiet.SetSound(quietUri, attributes);
        quiet.EnableVibration(false);
        quiet.LockscreenVisibility = NotificationVisibility.Private;
        manager.CreateNotificationChannel(quiet);

        var silent = new NotificationChannel(SilentChannel, "Silent messages", NotificationImportance.High)
        {
            Description = "New message alerts without sound."
        };
        silent.SetSound(null, null);
        silent.EnableVibration(false);
        silent.LockscreenVisibility = NotificationVisibility.Private;
        manager.CreateNotificationChannel(silent);
    }

    public void ShowMessage(string chatId, string? sender, int count, bool playSound, Action open)
    {
        if (!manager.AreNotificationsEnabled()) return;

        bool generic = string.IsNullOrWhiteSpace(sender) || count <= 0;
        string title = generic ? "YINWYR" : sender!;
        string body = generic || count <= 1 ? "New message" : $"{count} new messages";
        string channel = playSound ? QuietChannel : SilentChannel;
        int notificationId = generic ? GenericNotificationId : 2200 + StableHash(chatId);

        var publicVersion = new Notification.Builder(context, SilentChannel)
            .SetSmallIcon(Resource.Drawable.ic_stat_yinwyr)
            .SetContentTitle("YINWYR")
            .SetContentText("New message")
            .Build()!;
        var builder = new Notification.Builder(context, channel)
            .SetSmallIcon(Resource.Drawable.ic_stat_yinwyr)
            .SetContentTitle(title)
            .SetContentText(body)
            .SetAutoCancel(true)
            .SetCategory(Notification.CategoryMessage)
            .SetVisibility(NotificationVisibility.Private)
            .SetPublicVersion(publicVersion)
            .SetContentIntent(CreateOpenAppIntent(context, generic ? null : chatId));
        manager.Notify(notificationId, builder.Build()!);

        lock (gate) shown.Add(notificationId);
    }

    public void ShowCall(string chatId, string? caller, bool playSound, Action open)
    {
        if (!manager.AreNotificationsEnabled()) return;
        bool generic = string.IsNullOrWhiteSpace(caller);
        string title = generic ? "YINWYR" : caller!;
        string channel = playSound ? QuietChannel : SilentChannel;
        var publicVersion = new Notification.Builder(context, SilentChannel)
            .SetSmallIcon(Resource.Drawable.ic_stat_yinwyr)
            .SetContentTitle("YINWYR")
            .SetContentText("Incoming call")
            .Build()!;
        var builder = new Notification.Builder(context, channel)
            .SetSmallIcon(Resource.Drawable.ic_stat_yinwyr)
            .SetContentTitle(title)
            .SetContentText("Incoming call")
            .SetAutoCancel(true)
            .SetCategory(Notification.CategoryCall)
            .SetVisibility(NotificationVisibility.Private)
            .SetPublicVersion(publicVersion)
            .SetContentIntent(CreateOpenAppIntent(context, generic ? null : chatId));
        if (!generic && !string.IsNullOrWhiteSpace(chatId))
        {
            builder.AddAction(CreateCallAction(context, "Answer", CallNotificationActions.Accept, chatId, 1704, openApp: true));
            builder.AddAction(CreateCallAction(context, "Decline", CallNotificationActions.Decline, chatId, 1705, openApp: false));
        }
        manager.Notify(IncomingCallNotificationId, builder.Build()!);
        lock (gate) shown.Add(IncomingCallNotificationId);
    }

    public void ClearCall()
    {
        manager.Cancel(IncomingCallNotificationId);
        lock (gate) shown.Remove(IncomingCallNotificationId);
    }

    public void ClearAll()
    {
        int[] ids;
        lock (gate)
        {
            ids = [.. shown];
            shown.Clear();
        }
        foreach (int id in ids) manager.Cancel(id);
    }

    internal static Notification.Action CreateCallAction(Context context, string title, string action,
        string? chatId, int requestCode, bool openApp)
    {
        var intent = new Intent(context, openApp ? typeof(MainActivity) : typeof(AndroidCallActionReceiver));
        intent.SetAction(action);
        if (!string.IsNullOrWhiteSpace(chatId)) intent.PutExtra(ChatExtra, chatId);
        PendingIntentFlags flags = PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable;
        PendingIntent pending = openApp
            ? PendingIntent.GetActivity(context, requestCode, intent, flags)!
            : PendingIntent.GetBroadcast(context, requestCode, intent, flags)!;
        var icon = global::Android.Graphics.Drawables.Icon.CreateWithResource(context, Resource.Drawable.ic_stat_yinwyr);
        return new Notification.Action.Builder(icon, title, pending).Build()!;
    }

    internal static PendingIntent CreateOpenAppIntent(Context context, string? chatId)
    {
        var intent = new Intent(context, typeof(MainActivity));
        intent.SetAction(chatId is null ? "yinwyr.open" : "yinwyr.open.chat");
        if (!string.IsNullOrWhiteSpace(chatId)) intent.PutExtra(ChatExtra, chatId);
        intent.SetFlags(ActivityFlags.SingleTop);
        int requestCode = chatId is null ? GenericNotificationId : 2200 + StableHash(chatId);
        return PendingIntent.GetActivity(context, requestCode, intent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!;
    }

    private static int StableHash(string value)
    {
        uint hash = 2166136261;
        foreach (char c in value)
        {
            hash ^= c;
            hash *= 16777619;
        }
        return (int)(hash % 100000);
    }
}
