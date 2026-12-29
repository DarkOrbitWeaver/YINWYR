using System.Diagnostics;
using Avalonia.Controls;
using System.Net;
using System.Security.Cryptography;
using Avalonia.Threading;
using Yinwyr.Core;
using Yinwyr.Core.Calls;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Platform;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private readonly Func<AccountLifecycle, DirectCallSession, ICallMedia>? callMediaFactory;
    private readonly bool videoCallsSupported;
    private bool callStartsWithCamera;
    private ICallMedia? activeCall;
    private IncomingDirectCall? incomingCall;
    private string? activeCallChatId;
    private string? activeCallToken;
    private Action<CallConnectionState>? activeCallStateHandler;
    private Action<string>? activeCallFailedHandler;
    private Action? activeCallVideoStateHandler;
    private Action<CallVideoFrame>? activeCallVideoHandler;
    private Action<string>? activeCallVideoFailedHandler;
    private CallVideoFrame? pendingVideoFrame;
    private int videoFramePostBusy;
    private bool videoToggleBusy;
    private CancellationTokenSource? callSetupCancellation;
    private Task? callShutdown;
    private bool callBusy;
    private DispatcherTimer? incomingCallTimer;
    private readonly object pendingCallRefreshGate = new();
    private bool pendingCallRefreshBusy;
    private bool pendingCallRefreshQueued;
    private sealed record PendingCallAction(string Action, string? ChatId, string? CallToken, long ExpiresAtUnixSeconds);
    private PendingCallAction? pendingCallNotificationAction;

    public string? ActiveCallDisplayName =>
        activeCallChatId is not null && shell is not null ? shell.ConversationDisplayName(activeCallChatId) : null;

    public string? ActiveCallToken => activeCallToken;

    private void NotifyIncomingCall(AccountLifecycle owner, IncomingDirectCall call, string? caller)
    {
        if (notifications is null || shell is null) return;
        if (IsContentPrivate || !shell.NotificationShowPreview || string.IsNullOrWhiteSpace(caller))
        {
            notifications.ShowCall("", null, shell.NotificationSoundEnabled, () => OpenFromNotification(owner, null));
            if (shell.CallRingtoneEnabled) notifications.StartRinging(SoundCue.IncomingRing);
            return;
        }
        string callToken = CallIdToken(call);
        Action open = () => OpenFromNotification(owner, call.ChatId);
        Action answer = () =>
        {
            if (IsContentPrivate || shell?.NotificationShowPreview != true) return;
            OpenFromNotification(owner, call.ChatId);
            HandleCallNotificationAction(CallNotificationActions.Accept, call.ChatId, callToken);
        };
        Action decline = () =>
        {
            if (!IsContentPrivate && shell?.NotificationShowPreview == true)
                HandleCallNotificationAction(CallNotificationActions.Decline, call.ChatId, callToken);
        };
        notifications.ShowCall(call.ChatId, caller, shell.NotificationSoundEnabled, open, answer, decline, callToken);
        if (shell.CallRingtoneEnabled) notifications.StartRinging(SoundCue.IncomingRing);
    }

    private static string CallIdToken(IncomingDirectCall call) => Convert.ToHexString(call.Pending.CallId);

    private static bool MatchesCall(IncomingDirectCall call, string? chatId, string? callToken) =>
        !string.IsNullOrWhiteSpace(callToken) &&
        (string.IsNullOrWhiteSpace(chatId) || string.Equals(call.ChatId, chatId, StringComparison.Ordinal)) &&
        string.Equals(CallIdToken(call), callToken, StringComparison.OrdinalIgnoreCase);

    private static long PendingCallExpiry(IncomingDirectCall call, long now) =>
        call.Pending.ExpiresAtUnixSeconds > now ? call.Pending.ExpiresAtUnixSeconds : now + 120;

    private static IncomingDirectCall? FindPendingCall(IReadOnlyList<IncomingDirectCall> calls, PendingCallAction pending)
    {
        if (string.IsNullOrWhiteSpace(pending.CallToken)) return null;
        foreach (IncomingDirectCall call in calls)
        {
            if (!string.IsNullOrWhiteSpace(pending.ChatId) && call.ChatId != pending.ChatId) continue;
            if (string.Equals(CallIdToken(call), pending.CallToken, StringComparison.OrdinalIgnoreCase))
                return call;
        }
        return null;
    }

    // A call that arrived while the app was focused has no system notification yet.
    // Post it as soon as the app leaves the foreground so it is not missed.
    internal void RefreshIncomingCallNotificationForBackground()
    {
        if (stopped || stopping || incomingCall is not { } call || notifications is null || shell is null ||
            !shell.NotificationsEnabled || lifecycle is not { } owner)
            return;
        string? caller = IsContentPrivate ? null : shell.ConversationDisplayName(call.ChatId);
        NotifyIncomingCall(owner, call, caller);
    }

    private void WireCallEvents(AppShellView workspace)
    {
        workspace.StartCallRequested += RequestStartCall;
        workspace.StartVideoCallRequested += RequestStartVideoCall;
        workspace.AcceptCallRequested += RequestAcceptCall;
        workspace.DeclineCallRequested += RequestDeclineCall;
        workspace.ToggleCallMuteRequested += RequestToggleCallMute;
        workspace.ToggleCallDeafenRequested += RequestToggleCallDeafen;
        workspace.ToggleCameraRequested += RequestToggleCamera;
        workspace.ToggleScreenShareRequested += RequestToggleScreenShare;
        workspace.HangUpCallRequested += RequestHangUpCall;
    }

    private void UnwireCallEvents(AppShellView workspace)
    {
        workspace.StartCallRequested -= RequestStartCall;
        workspace.StartVideoCallRequested -= RequestStartVideoCall;
        workspace.AcceptCallRequested -= RequestAcceptCall;
        workspace.DeclineCallRequested -= RequestDeclineCall;
        workspace.ToggleCallMuteRequested -= RequestToggleCallMute;
        workspace.ToggleCallDeafenRequested -= RequestToggleCallDeafen;
        workspace.ToggleCameraRequested -= RequestToggleCamera;
        workspace.ToggleScreenShareRequested -= RequestToggleScreenShare;
        workspace.HangUpCallRequested -= RequestHangUpCall;
    }

    private void UpdateCallAvailability()
    {
        bool live = lifecycle is { } owner &&
            !signInNeeded && !deviceRemoved &&
            owner.SessionExpiresAtUnixSeconds > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool allowed = live && callMediaFactory is not null && AccountAvailability.CanUseCalls;
        if (!allowed && (activeCall is not null || incomingCall is not null || callBusy))
            BeginCallShutdownAsync(notifyServer: false);
        shell?.SetCallsAvailable(allowed, videoCallsSupported && callMediaFactory is not null);
    }

    private void RequestPendingCallRefresh()
    {
        if (stopped || stopping || pinLocked || lifecycle is not { } owner || shell is null ||
            owner.SessionExpiresAtUnixSeconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() ||
            callMediaFactory is null || !AccountAvailability.CanUseCalls)
            return;
        _ = RefreshPendingCallsAsync(owner, CancellationToken.None);
    }

    private async Task RefreshPendingCallsAsync(AccountLifecycle owner, CancellationToken ct)
    {
        if (callMediaFactory is null || !AccountAvailability.CanUseCalls)
            return;
        lock (pendingCallRefreshGate)
        {
            if (pendingCallRefreshBusy)
            {
                pendingCallRefreshQueued = true;
                return;
            }
            pendingCallRefreshBusy = true;
        }
        try
        {
            while (true)
            {
                await RefreshPendingCallsCoreAsync(owner, ct).ConfigureAwait(false);
                lock (pendingCallRefreshGate)
                {
                    if (ct.IsCancellationRequested)
                    {
                        pendingCallRefreshBusy = false;
                        pendingCallRefreshQueued = false;
                        return;
                    }
                    if (!pendingCallRefreshQueued)
                    {
                        pendingCallRefreshBusy = false;
                        return;
                    }
                    pendingCallRefreshQueued = false;
                }
            }
        }
        catch
        {
            lock (pendingCallRefreshGate)
            {
                pendingCallRefreshBusy = false;
                pendingCallRefreshQueued = false;
            }
            throw;
        }
    }

    private async Task RefreshPendingCallsCoreAsync(AccountLifecycle owner, CancellationToken ct)
    {
        try
        {
            IReadOnlyList<IncomingDirectCall> calls = await owner.GetPendingDirectCallsAsync(ct).ConfigureAwait(false);
            List<IncomingDirectCall>? toDecline = null;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (stopped || stopping || locking is not null || !ReferenceEquals(lifecycle, owner) || shell is null)
                    return;
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (pendingCallNotificationAction is { } queued && queued.ExpiresAtUnixSeconds <= now)
                    pendingCallNotificationAction = null;
                if (pendingCallNotificationAction is { } pendingCheck && FindPendingCall(calls, pendingCheck) is null)
                    pendingCallNotificationAction = null;
                if (calls.Count == 0)
                {
                    pendingCallNotificationAction = null;
                    notifications?.ClearCall();
                    if (incomingCall is not null && activeCall is null)
                    {
                        incomingCall = null;
                        shell.HideCallUi();
                    }
                    return;
                }
                if (activeCall is not null || incomingCall is not null || callBusy)
                {
                    // A second caller gets a prompt decline instead of ringing until timeout.
                    string? currentChatId = activeCallChatId ?? incomingCall?.ChatId;
                    toDecline = [];
                    foreach (IncomingDirectCall pending in calls)
                        if (currentChatId is null || pending.ChatId != currentChatId)
                            toDecline.Add(pending);
                    if (incomingCall is { } current) ApplyPendingCallAction(current);
                    return;
                }
                IncomingDirectCall next = calls[0];
                if (pendingCallNotificationAction is { } pendingAction)
                {
                    IncomingDirectCall? match = FindPendingCall(calls, pendingAction);
                    if (match is null)
                    {
                        pendingCallNotificationAction = null;
                    }
                    else
                    {
                        pendingCallNotificationAction = pendingAction with
                        {
                            ChatId = match.ChatId,
                            CallToken = CallIdToken(match),
                            ExpiresAtUnixSeconds = PendingCallExpiry(match, now)
                        };
                        next = match;
                    }
                }
                ShowIncomingCallIfAllowed(owner, next);
            });
            if (toDecline is null) return;
            foreach (IncomingDirectCall pending in toDecline)
            {
                try { await owner.DeclineDirectCallAsync(pending.ChatId, pending.Pending, ct).ConfigureAwait(false); }
                catch (Exception ex) when (IsCallFailure(ex))
                {
                    Trace.TraceWarning($"Busy call decline failed ({ex.GetType().Name}).");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or CryptographicException or
            InvalidOperationException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
        {
            Trace.TraceWarning($"Pending call refresh failed ({ex.GetType().Name}).");
        }
    }

    private void ShowIncomingCallIfAllowed(AccountLifecycle owner, IncomingDirectCall call)
    {
        if (stopped || stopping || locking is not null || operation is not null ||
            !ReferenceEquals(lifecycle, owner) || shell is null || activeCall is not null ||
            incomingCall is not null || callBusy)
            return;
        bool locked = pinLocked;
        bool visible = Content == shell;
        Window? window = TopLevel.GetTopLevel(this) as Window;
        bool focused = isForeground?.Invoke() ?? window?.IsActive == true;
        string caller = locked || !visible ? "YINWYR" : shell.ConversationDisplayName(call.ChatId);
        if ((locked || !focused) && notifications is not null && shell.NotificationsEnabled)
            NotifyIncomingCall(owner, call, locked || !visible || platformContentHidden ? null : caller);
        if (locked || !visible) return;
        incomingCall = call;
        StartIncomingCallTimeout(call);
        shell.ShowIncomingCall(call.ChatId, caller);
        ApplyPendingCallAction(call);
    }

    private void StartIncomingCallTimeout(IncomingDirectCall call)
    {
        StopIncomingCallTimeout();
        string token = CallIdToken(call);
        incomingCallTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(120) };
        incomingCallTimer.Tick += (_, _) =>
        {
            StopIncomingCallTimeout();
            if (incomingCall is not { } current || CallIdToken(current) != token) return;
            incomingCall = null;
            notifications?.ClearCall();
            shell?.HideCallUi();
        };
        incomingCallTimer.Start();
    }

    private void StopIncomingCallTimeout()
    {
        if (incomingCallTimer is null) return;
        incomingCallTimer.Stop();
        incomingCallTimer = null;
    }

    public void HandleCallNotificationAction(string action, string? chatId, string? callToken = null)
    {
        if (stopped || stopping || locking is not null) return;
        if (action == CallNotificationActions.Show)
        {
            shell?.RestoreCall();
            return;
        }
        if (action == CallNotificationActions.Accept && incomingCall is { } accept &&
            MatchesCall(accept, chatId, callToken) && CanBeginCallSetup())
        {
            RequestAcceptCall(accept.ChatId);
            return;
        }
        if (action == CallNotificationActions.Decline && incomingCall is { } decline &&
            MatchesCall(decline, chatId, callToken))
        {
            RequestDeclineCall(decline.ChatId);
            return;
        }
        if (action == CallNotificationActions.ToggleMute)
        {
            if (activeCall is not null && MatchesActiveCall(callToken)) RequestToggleCallMute();
            return;
        }
        if (action == CallNotificationActions.End)
        {
            if (activeCall is not null && MatchesActiveCall(callToken)) RequestHangUpCall();
            return;
        }
        if (action is not (CallNotificationActions.Accept or CallNotificationActions.Decline)) return;
        QueuePendingCallAction(action, chatId, callToken);
    }

    private bool MatchesActiveCall(string? callToken) =>
        !string.IsNullOrWhiteSpace(callToken) && activeCallToken is not null &&
        string.Equals(callToken, activeCallToken, StringComparison.OrdinalIgnoreCase);

    private void QueuePendingCallAction(string action, string? chatId, string? callToken)
    {
        if (string.IsNullOrWhiteSpace(callToken)) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long expires = now + 120;
        if (incomingCall is { } current && MatchesCall(current, chatId, callToken))
        {
            chatId = current.ChatId;
            callToken = CallIdToken(current);
            expires = PendingCallExpiry(current, now);
        }
        pendingCallNotificationAction = new PendingCallAction(action, chatId, callToken, expires);
        RequestPendingCallRefresh();
    }

    private void ApplyPendingCallAction(IncomingDirectCall call)
    {
        if (pendingCallNotificationAction is not { } pending) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (pending.ExpiresAtUnixSeconds <= now)
        {
            pendingCallNotificationAction = null;
            return;
        }
        if (!MatchesCall(call, pending.ChatId, pending.CallToken)) return;
        if (pending.Action == CallNotificationActions.Decline)
        {
            pendingCallNotificationAction = null;
            RequestDeclineCall(call.ChatId);
        }
        else if (pending.Action == CallNotificationActions.Accept && CanBeginCallSetup())
        {
            pendingCallNotificationAction = null;
            RequestAcceptCall(call.ChatId);
        }
    }

    internal void ResumePendingCallAction()
    {
        if (pendingCallNotificationAction is null) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (pendingCallNotificationAction.ExpiresAtUnixSeconds <= now)
        {
            pendingCallNotificationAction = null;
            return;
        }
        if (incomingCall is { } current)
        {
            ApplyPendingCallAction(current);
            if (pendingCallNotificationAction is null) return;
        }
        RequestPendingCallRefresh();
    }

    private bool CanBeginCallSetup()
    {
        return !stopped && !stopping && locking is null && operation is null && Content == shell &&
            !pinLocked && !platformContentHidden && callMediaFactory is not null && lifecycle is not null && shell is not null &&
            AccountAvailability.CanUseCalls && !callBusy && activeCall is null;
    }

    private bool CanUseCallUi(AccountLifecycle owner) =>
        !stopped && !stopping && locking is null && ReferenceEquals(lifecycle, owner) && shell is not null &&
        Content == shell && !pinLocked;

    private void RequestStartCall(string chatId) => RequestStartCall(chatId, video: false);

    private void RequestStartVideoCall(string chatId) => RequestStartCall(chatId, video: true);

    private void RequestStartCall(string chatId, bool video)
    {
        if (!CanBeginCallSetup() || incomingCall is not null || lifecycle is not { } owner || shell is null) return;
        if (video && !videoCallsSupported) return;
        Touch();
        var cancellation = new CancellationTokenSource();
        callSetupCancellation = cancellation;
        callBusy = true;
        shell.ShowOutgoingCall(chatId, shell.ConversationDisplayName(chatId), CallConnectionState.Connecting);
        if (shell.CallCuesEnabled) notifications?.StartRinging(SoundCue.OutgoingRing);
        _ = StartCallCoreAsync(owner, chatId, video, cancellation);
    }

    private async Task StartCallCoreAsync(AccountLifecycle owner, string chatId, bool video,
        CancellationTokenSource cancellation)
    {
        try
        {
            DirectCallSession call = await owner.StartDirectCallAsync(chatId, cancellation.Token).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!CanUseCallUi(owner) || !ReferenceEquals(callSetupCancellation, cancellation))
                {
                    _ = owner.LeaveCallAsync(call.CallId);
                    return;
                }
                BeginCallMedia(owner, call, video);
            });
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (IsCallFailure(ex))
        {
            await Dispatcher.UIThread.InvokeAsync(() => FailCallSetup(cancellation, ex));
        }
        finally
        {
            if (ReferenceEquals(callSetupCancellation, cancellation))
            {
                callSetupCancellation = null;
                callBusy = false;
            }
            cancellation.Dispose();
        }
    }

    private void RequestAcceptCall(string chatId)
    {
        if (!CanBeginCallSetup() || incomingCall is not { } incoming || incoming.ChatId != chatId ||
            lifecycle is not { } owner || shell is null)
            return;
        Touch();
        notifications?.ClearCall();
        incomingCall = null;
        var cancellation = new CancellationTokenSource();
        callSetupCancellation = cancellation;
        callBusy = true;
        shell.ShowOutgoingCall(chatId, shell.ConversationDisplayName(chatId), CallConnectionState.Connecting);
        _ = JoinCallCoreAsync(owner, incoming, cancellation);
    }

    private async Task JoinCallCoreAsync(AccountLifecycle owner, IncomingDirectCall incoming,
        CancellationTokenSource cancellation)
    {
        try
        {
            DirectCallSession call = await owner.JoinDirectCallAsync(incoming.ChatId, incoming.Pending, cancellation.Token)
                .ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!CanUseCallUi(owner) || !ReferenceEquals(callSetupCancellation, cancellation))
                {
                    _ = owner.LeaveCallAsync(call.CallId);
                    return;
                }
                BeginCallMedia(owner, call);
            });
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (IsCallFailure(ex))
        {
            await Dispatcher.UIThread.InvokeAsync(() => FailCallSetup(cancellation, ex));
        }
        finally
        {
            if (ReferenceEquals(callSetupCancellation, cancellation))
            {
                callSetupCancellation = null;
                callBusy = false;
            }
            cancellation.Dispose();
        }
    }

    private void BeginCallMedia(AccountLifecycle owner, DirectCallSession call, bool startVideo = false)
    {
        if (callMediaFactory is null || !CanUseCallUi(owner)) return;
        ICallMedia media;
        try
        {
            media = callMediaFactory(owner, call);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or NotSupportedException)
        {
            notifications?.ClearCall();
            shell?.HideCallUi();
            shell?.ShowOperationError("Call audio is unavailable.");
            _ = owner.LeaveCallAsync(call.CallId);
            return;
        }
        if (startVideo && !media.CanUseVideo)
        {
            _ = media.DisposeAsync();
            notifications?.ClearCall();
            shell?.HideCallUi();
            shell?.ShowOperationError("Video calls are unavailable on this device.");
            _ = owner.LeaveCallAsync(call.CallId);
            return;
        }
        _ = StopMediaPlaybackAsync();
        activeCall = media;
        callStartsWithCamera = startVideo;
        activeCallChatId = call.ChatId;
        activeCallToken = Convert.ToHexString(call.CallId);
        activeCallStateHandler = next => Dispatcher.UIThread.Post(() => OnCallStateChanged(media, next));
        activeCallFailedHandler = message => Dispatcher.UIThread.Post(() => OnCallFailed(media, message));
        activeCallVideoStateHandler = () => Dispatcher.UIThread.Post(() => { if (ReferenceEquals(activeCall, media)) SyncCallVideoState(media); });
        activeCallVideoHandler = frame => QueueCallVideoFrame(media, frame);
        activeCallVideoFailedHandler = message => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(activeCall, media)) return;
            SyncCallVideoState(media);
            shell?.ShowOperationError(message);
        });
        media.StateChanged += activeCallStateHandler;
        media.Failed += activeCallFailedHandler;
        media.VideoStateChanged += activeCallVideoStateHandler;
        media.VideoFrame += activeCallVideoHandler;
        media.VideoFailed += activeCallVideoFailedHandler;
        shell?.ShowOutgoingCall(call.ChatId, shell.ConversationDisplayName(call.ChatId), media.State);
        shell?.SetCallVideoCapabilities(media.CanUseVideo, media.CanUseScreenShare);
        SyncCallVideoState(media);
        _ = RunCallMediaAsync(media);
#if DEBUG
        _ = DebugRunCallDiagnosticsAsync(media);
#endif
    }

    private async Task RunCallMediaAsync(ICallMedia media)
    {
        try
        {
            await media.StartAsync(CancellationToken.None).ConfigureAwait(false);
            if (ReferenceEquals(activeCall, media) && callStartsWithCamera)
            {
                callStartsWithCamera = false;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (ReferenceEquals(activeCall, media) && media.CanUseVideo)
                        _ = ToggleVideoSourceAsync(media, CallVideoSourceKind.Camera);
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or HttpRequestException or
            CryptographicException or InvalidDataException or NotSupportedException)
        {
            Trace.TraceWarning($"Call media failed ({ex.GetType().Name})");
            await Dispatcher.UIThread.InvokeAsync(() => { if (ReferenceEquals(activeCall, media)) OnCallFailed(media, "The call ended unexpectedly."); });
        }
    }

    private void OnCallStateChanged(ICallMedia media, CallConnectionState next)
    {
        if (!ReferenceEquals(activeCall, media)) return;
        if (next is CallConnectionState.Connected)
        {
            notifications?.StopRinging();
            if (shell?.CallCuesEnabled == true) notifications?.PlaySoundCue(SoundCue.CallConnected);
        }
        if (next is CallConnectionState.Ended or CallConnectionState.Failed)
        {
            notifications?.StopRinging();
            if (next == CallConnectionState.Ended && shell?.CallCuesEnabled == true)
                notifications?.PlaySoundCue(SoundCue.CallEnded);
            BeginCallShutdownAsync(notifyServer: true);
            return;
        }
        if (activeCallChatId is not null) shell?.SetCallState(activeCallChatId, next);
    }

    private void OnCallFailed(ICallMedia media, string message)
    {
        if (!ReferenceEquals(activeCall, media)) return;
        notifications?.StopRinging();
        shell?.ShowOperationError(message);
        BeginCallShutdownAsync(notifyServer: true);
    }

    private void RequestDeclineCall(string chatId)
    {
        if (incomingCall is not { } incoming || incoming.ChatId != chatId || lifecycle is not { } owner || shell is null)
            return;
        notifications?.ClearCall();
        incomingCall = null;
        shell.HideCallUi();
        _ = DeclineCallAsync(owner, incoming);
    }

    private async Task DeclineCallAsync(AccountLifecycle owner, IncomingDirectCall incoming)
    {
        try
        {
            await owner.DeclineDirectCallAsync(incoming.ChatId, incoming.Pending).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsCallFailure(ex))
        {
            await Dispatcher.UIThread.InvokeAsync(() => shell?.ShowOperationError("Couldn't decline the call."));
        }
    }

    private void RequestToggleCallMute()
    {
        if (activeCall is not { } media) return;
        media.SetMuted(!media.IsMuted);
        shell?.SetCallMuted(media.IsMuted);
    }

    private void RequestToggleCallDeafen()
    {
        if (activeCall is not { } media) return;
        media.SetDeafened(!media.IsDeafened);
        shell?.SetCallDeafened(media.IsDeafened);
    }

    private void RequestToggleCamera() => ToggleVideoSource(CallVideoSourceKind.Camera);

    private void RequestToggleScreenShare() => ToggleVideoSource(CallVideoSourceKind.Screen);

    private void ToggleVideoSource(CallVideoSourceKind source)
    {
        if (activeCall is not { } media || videoToggleBusy) return;
        CallVideoSourceKind? next = media.ActiveLocalVideoKind == source ? null : source;
        _ = ToggleVideoSourceAsync(media, next);
    }

    private async Task ToggleVideoSourceAsync(ICallMedia media, CallVideoSourceKind? source)
    {
        videoToggleBusy = true;
        try
        {
            await media.SetVideoSourceAsync(source, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsCallFailure(ex) || ex is NotSupportedException)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ReferenceEquals(activeCall, media)) return;
                SyncCallVideoState(media);
                shell?.ShowOperationError(VideoFailureMessage(ex));
            });
        }
        finally
        {
            videoToggleBusy = false;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ReferenceEquals(activeCall, media)) SyncCallVideoState(media);
            });
        }
    }

    private void QueueCallVideoFrame(ICallMedia media, CallVideoFrame frame)
    {
        if (!ReferenceEquals(activeCall, media)) return;
        Interlocked.Exchange(ref pendingVideoFrame, frame);
        if (Interlocked.Exchange(ref videoFramePostBusy, 1) == 0)
            Dispatcher.UIThread.Post(() => DeliverCallVideoFrame(media), DispatcherPriority.Render);
    }

    private void DeliverCallVideoFrame(ICallMedia media)
    {
        try
        {
            while (true)
            {
                CallVideoFrame? frame = Interlocked.Exchange(ref pendingVideoFrame, null);
                if (frame is null) break;
                if (!ReferenceEquals(activeCall, media) || shell is null) continue;
                bool current = frame.Kind switch
                {
                    CallVideoFrameKind.LocalPreview => media.ActiveLocalVideoKind is not null,
                    CallVideoFrameKind.RemoteCamera => media.ActiveRemoteVideoKind == CallTrackKind.Video,
                    CallVideoFrameKind.RemoteScreen => media.ActiveRemoteVideoKind == CallTrackKind.Screen,
                    _ => false
                };
                if (current) shell.ShowCallVideoFrame(frame);
            }
        }
        finally
        {
            Interlocked.Exchange(ref videoFramePostBusy, 0);
            if (Volatile.Read(ref pendingVideoFrame) is not null && ReferenceEquals(activeCall, media) &&
                Interlocked.Exchange(ref videoFramePostBusy, 1) == 0)
                Dispatcher.UIThread.Post(() => DeliverCallVideoFrame(media), DispatcherPriority.Render);
        }
    }

    private void SyncCallVideoState(ICallMedia media)
    {
        shell?.SetCallVideoState(media.ActiveLocalVideoKind, media.ActiveRemoteVideoKind);
    }

    private void RequestHangUpCall()
    {
        notifications?.StopRinging();
        if (activeCall is not null && shell?.CallCuesEnabled == true) notifications?.PlaySoundCue(SoundCue.CallEnded);
        if (activeCall is null && callBusy)
        {
            StopIncomingCallTimeout();
            callSetupCancellation?.Cancel();
            callSetupCancellation = null;
            callBusy = false;
            incomingCall = null;
            notifications?.ClearCall();
            shell?.HideCallUi();
            return;
        }
        if (activeCall is null) return;
        BeginCallShutdownAsync(notifyServer: true);
    }

    private Task? BeginCallShutdownAsync(bool notifyServer)
    {
        pendingCallNotificationAction = null;
        StopIncomingCallTimeout();
        notifications?.ClearCall();
        incomingCall = null;
        callStartsWithCamera = false;
        callBusy = false;
        callSetupCancellation?.Cancel();
        ICallMedia? media = activeCall;
        activeCall = null;
        activeCallChatId = null;
        activeCallToken = null;
        shell?.HideCallUi();
        if (media is null) return null;
        UnsubscribeCallMedia(media);
        Task shutdown = ShutdownMediaAsync(media, notifyServer);
        callShutdown = shutdown;
        return shutdown;
    }

    private async Task EnsureCallShutdownAsync(bool notifyServer)
    {
        Task? shutdown = callShutdown;
        if (shutdown is null && (activeCall is not null || incomingCall is not null || callBusy))
            shutdown = BeginCallShutdownAsync(notifyServer);
        callShutdown = null;
        if (shutdown is not null) await shutdown.ConfigureAwait(false);
    }

    private static async Task ShutdownMediaAsync(ICallMedia media, bool notifyServer)
    {
        Exception? failure = null;
        try
        {
            if (notifyServer) await media.HangUpAsync().ConfigureAwait(false);
            else await media.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or HttpRequestException or
            CryptographicException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
        {
            failure = ex;
        }
        finally
        {
            await media.DisposeAsync().ConfigureAwait(false);
        }
        if (failure is not null) Trace.TraceWarning($"Call media shutdown failed ({failure.GetType().Name}).");
    }

    private void UnsubscribeCallMedia(ICallMedia media)
    {
        if (activeCallStateHandler is not null) media.StateChanged -= activeCallStateHandler;
        if (activeCallFailedHandler is not null) media.Failed -= activeCallFailedHandler;
        if (activeCallVideoStateHandler is not null) media.VideoStateChanged -= activeCallVideoStateHandler;
        if (activeCallVideoHandler is not null) media.VideoFrame -= activeCallVideoHandler;
        if (activeCallVideoFailedHandler is not null) media.VideoFailed -= activeCallVideoFailedHandler;
        activeCallStateHandler = null;
        activeCallFailedHandler = null;
        activeCallVideoStateHandler = null;
        activeCallVideoHandler = null;
        activeCallVideoFailedHandler = null;
        Interlocked.Exchange(ref pendingVideoFrame, null);
        Interlocked.Exchange(ref videoFramePostBusy, 0);
    }

    private void FailCallSetup(CancellationTokenSource cancellation, Exception ex)
    {
        notifications?.StopRinging();
        if (!ReferenceEquals(callSetupCancellation, cancellation)) return;
        notifications?.ClearCall();
        shell?.HideCallUi();
        if (ex is not OperationCanceledException) shell?.ShowOperationError(CallFailureMessage(ex));
    }

    private static bool IsCallFailure(Exception ex) =>
        ex is HttpRequestException or IOException or CryptographicException or InvalidOperationException or
            InvalidDataException or OperationCanceledException or ObjectDisposedException or NotSupportedException;

    private static string VideoFailureMessage(Exception ex) => ex switch
    {
        NotSupportedException => "Video isn't available in this call.",
        IOException => "Camera or screen capture is unavailable.",
        HttpRequestException => "Couldn't connect video.",
        _ => "Couldn't start video."
    };

    private static string CallFailureMessage(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.ServiceUnavailable } => "Calls are unavailable right now.",
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } =>
            "Sign in again to start a call.",
        IOException => "No microphone or speaker is available.",
        CryptographicException => "This conversation is not ready for a secure call.",
        _ => "Couldn't start the call."
    };
}
