using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Media;
using Android.OS;
using System.Threading;
using Yinwyr.Views;

namespace Yinwyr.Android;

// Local Android notifications. There is no Firebase or third-party push sender.
internal sealed class AndroidNotificationPresenter : INotificationPresenter
{
    internal const string ConnectionChannel = "yinwyr_connection";
    internal const string CallChannel = "yinwyr_calls_v2";
    internal const string CallSilentChannel = "yinwyr_calls_silent_v2";
    internal const string CallOngoingChannel = "yinwyr_calls_ongoing_v2";
    internal const string MediaPlaybackChannel = "yinwyr_media_playback";
    private const string LegacyCallChannel = "yinwyr_call";
    internal const int CallNotificationId = 1702;
    internal const int IncomingCallNotificationId = 1703;
    internal const int MediaNotificationId = 1704;
    internal const string ChatExtra = "yinwyr.chat_id";
    internal const string CallTokenExtra = "yinwyr.call_id";
    internal const string OpenChatAction = "yinwyr.open.chat";
    private const string LaunchTokenExtra = "yinwyr.notification_launch";
    private static readonly string LaunchToken = Guid.NewGuid().ToString("N");
    internal const string ReplyAction = "yinwyr.reply";
    internal const string ReplyTextKey = "yinwyr.reply.text";
    internal const int ConnectionNotificationId = 1701;
    // Android draws the small icon as a white mask on this colour. Without it, Android 12+
    // fills the icon circle with the wallpaper accent, which is not part of the YINWYR palette.
    internal const int AccentColor = unchecked((int)0xFF2E2E2E);
    private const string QuietChannel = "yinwyr_messages_v2_quiet";
    private const string SilentChannel = "yinwyr_messages_v2_silent";
    private const string LegacyQuietChannel = "yinwyr_messages_quiet";
    private const string LegacySilentChannel = "yinwyr_messages_silent";
    private const int GenericNotificationId = 2100;
    private const int MessageNotificationBase = 2200;
    private const int MessageNotificationCount = 100000;
    private readonly Context context;
    private readonly NotificationManager manager;
    private static readonly object ChannelGate = new();
    private static bool channelsReady;
    private static Bitmap? largeIcon;

    internal static Bitmap? LargeIcon(Context context)
    {
        if (largeIcon is not null) return largeIcon;
        try
        {
            var drawable = context.GetDrawable(Resource.Drawable.ic_notif_large);
            if (drawable is null) return null;
            var bitmap = Bitmap.CreateBitmap(192, 192, Bitmap.Config.Argb8888!)!;
            using var canvas = new Canvas(bitmap);
            drawable.SetBounds(0, 0, 192, 192);
            drawable.Draw(canvas);
            largeIcon = bitmap;
            return bitmap;
        }
        catch (Java.Lang.Exception)
        {
            return null;
        }
    }
    private readonly HashSet<int> shown = [];
    private static readonly Dictionary<string, Action<string>> ReplyHandlers = new(StringComparer.Ordinal);
    private static int contentHidden = 1;
    private readonly object gate = new();
    private bool incomingCallOnService;

    // Fail closed until the account host reports an unlocked, non-private workspace.
    internal static bool IsContentHidden => Volatile.Read(ref contentHidden) != 0;

    public AndroidNotificationPresenter(Context context)
    {
        this.context = context;
        manager = (NotificationManager)context.GetSystemService(Context.NotificationService)!;
    }

    internal static void EnsureChannels(Context context)
    {
        lock (ChannelGate)
        {
            if (channelsReady) return;
            CreateChannels(context);
            channelsReady = true;
        }
    }

    private static void CreateChannels(Context context)
    {
        using var trace = new AndroidTraceScope("YINWYR notification channels");
#if YINWYR_PERFORMANCE_TRACE
        long started = Yinwyr.Core.PerformanceTrace.Timestamp();
#endif
        var manager = (NotificationManager)context.GetSystemService(Context.NotificationService)!;

        var connection = new NotificationChannel(ConnectionChannel, "Background connection", NotificationImportance.Low)
        {
            Description = "Keeps YINWYR connected for new messages."
        };
        connection.SetSound(null, null);
        connection.EnableVibration(false);
        connection.SetShowBadge(false);
        connection.LockscreenVisibility = NotificationVisibility.Secret;

        var media = new NotificationChannel(MediaPlaybackChannel, "Audio playback", NotificationImportance.Low)
        {
            Description = "Shows the audio currently playing."
        };
        media.SetSound(null, null);
        media.EnableVibration(false);
        media.SetShowBadge(false);
        media.LockscreenVisibility = NotificationVisibility.Private;

        // An installed channel cannot be raised to high importance. Remove only
        // channels from the older IDs when they actually exist.
        foreach (var channel in manager.NotificationChannels ?? [])
        {
            string? id = channel.Id;
            if (id is LegacyCallChannel or LegacyQuietChannel or LegacySilentChannel)
                manager.DeleteNotificationChannel(id);
        }

        var quietUri = global::Android.Net.Uri.Parse("android.resource://" + context.PackageName + "/" + Resource.Raw.notification_chime);
        var attributesBuilder = new AudioAttributes.Builder()!;
        attributesBuilder.SetUsage(AudioUsageKind.Notification);
        attributesBuilder.SetContentType(AudioContentType.Sonification);
        var attributes = attributesBuilder.Build()!;

        var call = new NotificationChannel(CallChannel, "Calls", NotificationImportance.High)
        {
            Description = "Incoming calls and the active call."
        };
        call.SetSound(quietUri, attributes);
        call.EnableVibration(false);
        call.SetShowBadge(false);
        call.LockscreenVisibility = NotificationVisibility.Private;

        var callSilent = new NotificationChannel(CallSilentChannel, "Calls without sound", NotificationImportance.High)
        {
            Description = "Incoming calls without sound."
        };
        callSilent.SetSound(null, null);
        callSilent.EnableVibration(false);
        callSilent.SetShowBadge(false);
        callSilent.LockscreenVisibility = NotificationVisibility.Private;

        // The in-app call banner is the active-call UI. A default-importance
        // channel updates the shade without covering the banner with a heads-up.
        var ongoing = new NotificationChannel(CallOngoingChannel, "Active calls", NotificationImportance.Default)
        {
            Description = "Keeps the active call visible in the notification shade."
        };
        ongoing.SetSound(null, null);
        ongoing.EnableVibration(false);
        ongoing.SetShowBadge(false);
        ongoing.LockscreenVisibility = NotificationVisibility.Private;

        var quiet = new NotificationChannel(QuietChannel, "Messages", NotificationImportance.High)
        {
            Description = "New message alerts with the quiet YINWYR chime."
        };
        quiet.SetSound(quietUri, attributes);
        quiet.EnableVibration(false);
        quiet.LockscreenVisibility = NotificationVisibility.Private;

        var silent = new NotificationChannel(SilentChannel, "Silent messages", NotificationImportance.High)
        {
            Description = "New message alerts without sound."
        };
        silent.SetSound(null, null);
        silent.EnableVibration(false);
        silent.LockscreenVisibility = NotificationVisibility.Private;
        manager.CreateNotificationChannels([connection, media, call, callSilent, ongoing, quiet, silent]);
#if YINWYR_PERFORMANCE_TRACE
        Yinwyr.Core.PerformanceTrace.Record("notification-channels-us",
            Yinwyr.Core.PerformanceTrace.Microseconds(started, Yinwyr.Core.PerformanceTrace.Timestamp()));
#endif
    }

    public void ShowMessage(string chatId, string? sender, int count, string? preview, bool playSound, Action open, Action<string>? reply = null)
    {
        if (!manager.AreNotificationsEnabled()) return;
        EnsureChannels(context);

        bool generic = IsContentHidden || string.IsNullOrWhiteSpace(sender) || count <= 0;
        string cleaned = NotificationText.Clean(preview);
        string title = generic ? "YINWYR" : count > 1 ? $"{sender} · {count}" : sender!;
        string body = generic ? "New message"
            : cleaned.Length > 0 ? cleaned
            : count <= 1 ? "New message" : $"{count} new messages";
        string channel = playSound ? QuietChannel : SilentChannel;
        int notificationId = generic ? GenericNotificationId : MessageNotificationId(chatId);

        var publicVersion = new Notification.Builder(context, SilentChannel)
            .SetSmallIcon(Resource.Drawable.ic_stat_yinwyr)
            .SetColor(AndroidNotificationPresenter.AccentColor)
            .SetLargeIcon(LargeIcon(context))
            .SetContentTitle("YINWYR")
            .SetContentText("New message")
            .Build()!;
        var builder = new Notification.Builder(context, channel)
            .SetSmallIcon(Resource.Drawable.ic_stat_yinwyr)
            .SetColor(AndroidNotificationPresenter.AccentColor)
            .SetLargeIcon(LargeIcon(context))
            .SetContentTitle(title)
            .SetContentText(body)
            .SetAutoCancel(true)
            .SetCategory(Notification.CategoryMessage)
            .SetVisibility(NotificationVisibility.Private)
            .SetPublicVersion(publicVersion)
            .SetContentIntent(CreateOpenAppIntent(context, generic ? null : chatId));
        if (!generic && reply is not null)
        {
            lock (ReplyHandlers) ReplyHandlers[chatId] = reply;
            var remoteInput = new RemoteInput.Builder(ReplyTextKey).SetLabel("Reply").Build();
            var replyIntent = new Intent(context, typeof(AndroidReplyReceiver));
            replyIntent.SetAction(ReplyAction);
            replyIntent.PutExtra(ChatExtra, chatId);
            // The system attaches RemoteInput results to the intent, so this one
            // PendingIntent must stay mutable. It targets our non-exported receiver
            // and the handler is consumed on first use.
            var replyPending = PendingIntent.GetBroadcast(context, notificationId, replyIntent,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Mutable)!;
            var replyIcon = global::Android.Graphics.Drawables.Icon.CreateWithResource(context, Resource.Drawable.ic_stat_yinwyr);
            var replyAction = new Notification.Action.Builder(replyIcon, "Reply", replyPending)
                .AddRemoteInput(remoteInput).Build()!;
            builder.AddAction(replyAction);
        }
        else
        {
            lock (ReplyHandlers) ReplyHandlers.Remove(chatId);
        }
        var bigText = new Notification.BigTextStyle();
        bigText.BigText(body);
        builder.SetStyle(bigText);
        manager.Notify(notificationId, builder.Build()!);

        lock (gate) shown.Add(notificationId);
    }

    public void ShowCall(string chatId, string? caller, bool playSound, Action open, Action? answer = null, Action? decline = null, string? callToken = null)
    {
        if (!manager.AreNotificationsEnabled()) return;
        EnsureChannels(context);
        bool generic = IsContentHidden || string.IsNullOrWhiteSpace(caller);
        string title = generic ? "YINWYR" : caller!;
        bool actionable = !generic && !string.IsNullOrWhiteSpace(chatId);

        // Android rejects CallStyle unless the notification belongs to a foreground
        // service or has a full-screen intent. The inbox service is already alive
        // while notifications are enabled, so it owns the ringing notification.
        if (actionable && AndroidInboxService.Current is { } inbox)
        {
            Notification call = BuildIncomingNotification(chatId!, title, generic: false, playSound, callStyle: true, callToken);
            if (inbox.ShowIncomingCallNotification(call))
            {
                incomingCallOnService = true;
                lock (gate) shown.Add(IncomingCallNotificationId);
                return;
            }
        }

        try
        {
            Notification plain = BuildIncomingNotification(chatId, title, generic, playSound, callStyle: false, callToken);
            manager.Notify(IncomingCallNotificationId, plain);
            lock (gate) shown.Add(IncomingCallNotificationId);
        }
        catch (Java.Lang.Exception)
        {
            // A notification failure must never take down a ringing call.
        }
    }

    private Notification BuildIncomingNotification(string? chatId, string title, bool generic, bool playSound, bool callStyle, string? callToken)
    {
        string channel = playSound ? CallChannel : CallSilentChannel;
        var publicVersion = new Notification.Builder(context, CallSilentChannel)
            .SetSmallIcon(Resource.Drawable.ic_stat_yinwyr)
            .SetColor(AndroidNotificationPresenter.AccentColor)
            .SetLargeIcon(LargeIcon(context))
            .SetContentTitle("YINWYR")
            .SetContentText("Incoming call")
            .SetCategory(Notification.CategoryCall)
            .Build()!;
        var builder = new Notification.Builder(context, channel)
            .SetSmallIcon(Resource.Drawable.ic_stat_yinwyr)
            .SetColor(AndroidNotificationPresenter.AccentColor)
            .SetLargeIcon(LargeIcon(context))
            .SetContentTitle(title)
            .SetContentText("Incoming call")
            .SetCategory(Notification.CategoryCall)
            .SetVisibility(NotificationVisibility.Private)
            .SetPublicVersion(publicVersion)
            .SetOnlyAlertOnce(true)
            .SetContentIntent(CreateOpenAppIntent(context, generic ? null : chatId));
        if (generic || string.IsNullOrWhiteSpace(chatId))
        {
            builder.SetAutoCancel(true);
            return builder.Build()!;
        }
        if (callStyle)
        {
            var personBuilder = new Person.Builder();
            personBuilder.SetName(title);
            personBuilder.SetImportant(true);
            var person = personBuilder.Build()!;
            PendingIntent decline = CreateCallPendingIntent(context, CallNotificationActions.Decline, chatId, 1705, openApp: false, callToken: callToken);
            PendingIntent answer = CreateCallPendingIntent(context, CallNotificationActions.Accept, chatId, 1704, openApp: true, callToken: callToken);
            builder.SetStyle(Notification.CallStyle.ForIncomingCall(person, decline, answer));
            builder.AddPerson(person);
            builder.SetOngoing(true);
            builder.SetAutoCancel(false);
            return builder.Build()!;
        }
        builder.SetAutoCancel(true);
        builder.AddAction(CreateCallAction(context, "Answer", CallNotificationActions.Accept, chatId, 1704, openApp: true, callToken: callToken));
        builder.AddAction(CreateCallAction(context, "Decline", CallNotificationActions.Decline, chatId, 1705, openApp: false, callToken: callToken));
        return builder.Build()!;
    }

    private readonly object soundGate = new();
    private CancellationTokenSource? ringCts;

    public void ClearCall()
    {
        StopRinging();
        if (incomingCallOnService)
        {
            incomingCallOnService = false;
            AndroidInboxService.Current?.RestoreConnectionNotification();
        }
        manager.Cancel(IncomingCallNotificationId);
        lock (gate) shown.Remove(IncomingCallNotificationId);
    }

    public void ClearAll()
    {
        StopRinging();
        if (incomingCallOnService)
        {
            incomingCallOnService = false;
            AndroidInboxService.Current?.RestoreConnectionNotification();
        }
        int[] ids;
        lock (gate)
        {
            ids = [.. shown];
            shown.Clear();
        }
        foreach (int id in ids) manager.Cancel(id);
        // Message alerts outlive a process restart, so also cancel any alerts of
        // this shape that an earlier presenter instance posted.
        try
        {
            foreach (var notification in manager.GetActiveNotifications() ?? [])
            {
                if (!string.Equals(notification.PackageName, context.PackageName, StringComparison.Ordinal)) continue;
                int id = notification.Id;
                if (id == GenericNotificationId || id == IncomingCallNotificationId ||
                    (id >= MessageNotificationBase && id < MessageNotificationBase + MessageNotificationCount))
                    manager.Cancel(id);
            }
        }
        catch (Java.Lang.Exception ex)
        {
            global::Android.Util.Log.Warn("Yinwyr", "Notification scrub failed: " + ex.GetType().Name);
            // Retain previously shown IDs so a subsequent ClearAll retries cancelling them.
            lock (gate) foreach (int id in ids) shown.Add(id);
        }
        lock (ReplyHandlers) ReplyHandlers.Clear();
    }

    public void SetContentHidden(bool hidden)
    {
        bool changed = (Volatile.Read(ref contentHidden) != 0) != hidden;
        Volatile.Write(ref contentHidden, hidden ? 1 : 0);
        if (hidden) ClearAll();
        AndroidCallService.Current?.RefreshPrivacyState();
        AndroidPlaybackControls.RefreshPrivacyState();
        if (changed && !hidden && context is MainActivity activity)
            activity.OnNotificationContentVisible();
    }

    internal static int MessageNotificationId(string chatId) => MessageNotificationBase + StableHash(chatId);

    internal static bool DeliverReply(string chatId, string text)
    {
        if (IsContentHidden) return false;
        Action<string>? handler;
        lock (ReplyHandlers) ReplyHandlers.Remove(chatId, out handler);
        if (handler is null) return false;
        handler(text);
        return true;
    }

    internal static PendingIntent CreateCallPendingIntent(Context context, string action, string? chatId,
        int requestCode, bool openApp, string? callToken = null)
    {
        var intent = new Intent(context, openApp ? typeof(MainActivity) : typeof(AndroidCallActionReceiver));
        intent.SetAction(action);
        if (!string.IsNullOrWhiteSpace(chatId)) intent.PutExtra(ChatExtra, chatId);
        if (!string.IsNullOrWhiteSpace(callToken)) intent.PutExtra(CallTokenExtra, callToken);
        if (openApp) MarkNotificationLaunch(intent);
        PendingIntentFlags flags = PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable;
        return openApp
            ? PendingIntent.GetActivity(context, requestCode, intent, flags)!
            : PendingIntent.GetBroadcast(context, requestCode, intent, flags)!;
    }

    internal static Notification.Action CreateCallAction(Context context, string title, string action,
        string? chatId, int requestCode, bool openApp, string? callToken = null)
    {
        PendingIntent pending = CreateCallPendingIntent(context, action, chatId, requestCode, openApp, callToken);
        var icon = global::Android.Graphics.Drawables.Icon.CreateWithResource(context, Resource.Drawable.ic_stat_yinwyr);
        return new Notification.Action.Builder(icon, title, pending).Build()!;
    }

    internal static PendingIntent CreateOpenAppIntent(Context context, string? chatId)
    {
        var intent = new Intent(context, typeof(MainActivity));
        intent.SetAction(chatId is null ? "yinwyr.open" : OpenChatAction);
        if (!string.IsNullOrWhiteSpace(chatId))
        {
            intent.PutExtra(ChatExtra, chatId);
            MarkNotificationLaunch(intent);
        }
        intent.SetFlags(ActivityFlags.SingleTop);
        int requestCode = chatId is null ? GenericNotificationId : MessageNotificationId(chatId);
        return PendingIntent.GetActivity(context, requestCode, intent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!;
    }

    // MainActivity is exported. Only app-owned notification intents may carry a route.
    internal static void MarkNotificationLaunch(Intent intent) => intent.PutExtra(LaunchTokenExtra, LaunchToken);

    internal static bool ConsumeNotificationLaunch(Intent intent)
    {
        try
        {
            if (!string.Equals(intent.GetStringExtra(LaunchTokenExtra), LaunchToken, StringComparison.Ordinal)) return false;
            intent.RemoveExtra(LaunchTokenExtra);
            return true;
        }
        catch (Java.Lang.RuntimeException) { return false; }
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

    public void PlaySoundCue(SoundCue cue)
    {
        if (IsContentHidden || !CanPlayCue()) return;
        lock (soundGate)
        {
            if (ringCts is not null && cue == SoundCue.Message) return;
        }
        bool inCallCue = cue is SoundCue.CallConnected or SoundCue.CallEnded;
        byte[] wav = SoundCueLibrary.GetWav(cue);
        _ = System.Threading.Tasks.Task.Run(() => PlayPcmOnce(wav, CancellationToken.None, isRing: false, inCallCue: inCallCue));
    }

    public void StartRinging(SoundCue cue)
    {
        if (IsContentHidden || !CanPlayCue()) return;
        StopRinging();
        var cts = new CancellationTokenSource();
        lock (soundGate) ringCts = cts;
        byte[] wav = SoundCueLibrary.GetWav(cue);
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                while (!cts.IsCancellationRequested && CanPlayCue())
                {
                    if (!PlayPcmOnce(wav, cts.Token, isRing: true)) break;
                }
            }
            finally
            {
                lock (soundGate) { if (ReferenceEquals(ringCts, cts)) ringCts = null; }
                cts.Dispose();
            }
        });
    }

    public void StopRinging()
    {
        CancellationTokenSource? cts;
        lock (soundGate)
        {
            cts = ringCts;
            ringCts = null;
        }
        // Only signal cancellation here; the ring worker owns its AudioTrack and disposes cts in finally.
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private bool CanPlayCue()
    {
        var audio = context.GetSystemService(Context.AudioService) as AudioManager;
        if (audio is null || audio.RingerMode != RingerMode.Normal) return false;
        // Respect Android Do Not Disturb (Priority / Alarms / Total Silence).
        return manager.CurrentInterruptionFilter == InterruptionFilter.All;
    }

    private bool PlayPcmOnce(byte[] wav, CancellationToken ct, bool isRing, bool inCallCue = false)
    {
        if (wav.Length <= 44 || ct.IsCancellationRequested) return false;
        int pcmLen = wav.Length - 44;
        using var attrsBuilder = new AudioAttributes.Builder();
        var usage = isRing
            ? AudioUsageKind.NotificationRingtone
            : inCallCue
                ? AudioUsageKind.VoiceCommunicationSignalling
                : AudioUsageKind.Notification;
        using var attrs = attrsBuilder
            .SetUsage(usage)!
            .SetContentType(AudioContentType.Sonification)!
            .Build();
        using var fmtBuilder = new AudioFormat.Builder();
        using var fmt = fmtBuilder
            .SetEncoding(Encoding.Pcm16bit)!
            .SetSampleRate(22050)!
            .SetChannelMask(ChannelOut.Mono)!
            .Build();
        using var trackBuilder = new AudioTrack.Builder();
        AudioTrack? track = null;
        try
        {
            track = trackBuilder
                .SetAudioAttributes(attrs!)!
                .SetAudioFormat(fmt!)!
                .SetBufferSizeInBytes(Math.Max(pcmLen, 4096))!
                .SetTransferMode(AudioTrackMode.Stream)!
                .Build();
            if (track is null || ct.IsCancellationRequested) return false;
            track.Play();
            int offset = 44;
            while (offset < wav.Length && !ct.IsCancellationRequested)
            {
                int chunk = Math.Min(2048, wav.Length - offset);
                int wrote = track.Write(wav, offset, chunk);
                if (wrote <= 0) return false;
                offset += wrote;
            }
            if (!ct.IsCancellationRequested)
                ct.WaitHandle.WaitOne(120);
            return !ct.IsCancellationRequested;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("Yinwyr", "Audio cue playback failed: " + ex.GetType().Name);
            return false;
        }
        finally
        {
            try { track?.Stop(); } catch (Exception) { }
            try { track?.Release(); } catch (Exception) { }
        }
    }
}
