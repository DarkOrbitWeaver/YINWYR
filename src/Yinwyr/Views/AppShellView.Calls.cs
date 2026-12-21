using System.Diagnostics;
using Avalonia.Threading;
using Yinwyr.Core;
using Yinwyr.Core.Calls;
using Yinwyr.Core.Platform;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    private readonly CallView callSurface = new();
    private readonly CallStripView callStrip;
    private readonly Stopwatch callClock = new();
    private readonly DispatcherTimer callClockTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private string? callChatId;

    internal event Action<string>? StartCallRequested;
    internal event Action<string>? StartVideoCallRequested;
    internal event Action<string>? AcceptCallRequested;
    internal event Action<string>? DeclineCallRequested;
    internal event Action? ToggleCallMuteRequested;
    internal event Action? ToggleCallDeafenRequested;
    internal event Action? ToggleCameraRequested;
    internal event Action? ToggleScreenShareRequested;
    internal event Action? HangUpCallRequested;
    internal bool CallSurfaceVisible => callSurface.IsVisible;
    internal bool CallStripVisible => callStrip.IsVisible;

    private void InitializeCallUi()
    {
        callSurface.MinimizeRequested += MinimizeCall;
        callSurface.AcceptRequested += () => { if (callChatId is not null) AcceptCallRequested?.Invoke(callChatId); };
        callSurface.DeclineRequested += () => { if (callChatId is not null) DeclineCallRequested?.Invoke(callChatId); };
        callSurface.ToggleMuteRequested += () => ToggleCallMuteRequested?.Invoke();
        callSurface.ToggleDeafenRequested += () => ToggleCallDeafenRequested?.Invoke();
        callSurface.ToggleCameraRequested += () => ToggleCameraRequested?.Invoke();
        callSurface.ToggleScreenShareRequested += () => ToggleScreenShareRequested?.Invoke();
        callSurface.EndRequested += () => HangUpCallRequested?.Invoke();

        callStrip.RestoreRequested += RestoreCall;
        callStrip.DismissRequested += DismissCallBanner;
        callStrip.AcceptRequested += () => { if (callChatId is not null) AcceptCallRequested?.Invoke(callChatId); };
        callStrip.DeclineRequested += () => { if (callChatId is not null) DeclineCallRequested?.Invoke(callChatId); };
        callStrip.ToggleMuteRequested += () => ToggleCallMuteRequested?.Invoke();
        callStrip.ToggleDeafenRequested += () => ToggleCallDeafenRequested?.Invoke();
        callStrip.ToggleCameraRequested += () => ToggleCameraRequested?.Invoke();
        callStrip.ToggleScreenShareRequested += () => ToggleScreenShareRequested?.Invoke();
        callStrip.EndRequested += () => HangUpCallRequested?.Invoke();

        callClockTimer.Tick += (_, _) => UpdateCallClock();
        callSurface.IsVisible = false;
        callStrip.IsVisible = false;
    }

    internal void SetCallsAvailable(bool available, bool videoAvailable = false)
    {
        bool allowed = available && AccountAvailability.CanUseCalls;
        chatPane.SetCallAccess(allowed, videoAvailable);
        inspectorPane.SetCallAccess(allowed, videoAvailable);
        if (!allowed) HideCallUi();
    }

    internal void ShowIncomingCall(string chatId, string displayName)
    {
        CloseTransientCallOverlays();
        callBannerHidden = false;
        ResetCallClock();
        callChatId = chatId;
        string identity = ConversationPeerAccountId(chatId) ?? chatId;
        callSurface.ShowIncoming(displayName, identity);
        callStrip.ShowIncoming(displayName, identity);
        callSurface.SetVideoCapabilities(false, false);
        callStrip.SetVideoCapabilities(false, false);
        ShowCallUi();
    }

    internal void ShowOutgoingCall(string chatId, string displayName, CallConnectionState state)
    {
        CloseTransientCallOverlays();
        callBannerHidden = false;
        ResetCallClock();
        callChatId = chatId;
        string identity = ConversationPeerAccountId(chatId) ?? chatId;
        callSurface.ShowActive(displayName, state, identity);
        callStrip.ShowActive(displayName, state, identity);
        callSurface.SetVideoCapabilities(false, false);
        callStrip.SetVideoCapabilities(false, false);
        ShowCallUi();
    }

    internal void SetCallState(string chatId, CallConnectionState state)
    {
        if (callChatId != chatId) return;
        callSurface.SetState(state);
        callStrip.SetState(state);
        if (state == CallConnectionState.Connected && !callClock.IsRunning)
        {
            callClock.Restart();
            callClockTimer.Start();
            UpdateCallClock();
        }
        else if (state is CallConnectionState.Ended or CallConnectionState.Failed)
        {
            callClockTimer.Stop();
            callClock.Stop();
        }
    }

    internal void SetCallMuted(bool muted)
    {
        callSurface.SetMuted(muted);
        callStrip.SetMuted(muted);
    }

    internal void SetCallDeafened(bool deafened)
    {
        callSurface.SetDeafened(deafened);
        callStrip.SetDeafened(deafened);
    }

    internal void SetCallVideoCapabilities(bool camera, bool screen)
    {
        callSurface.SetVideoCapabilities(camera, screen);
        callStrip.SetVideoCapabilities(camera, screen);
    }

    internal void SetCallVideoState(CallVideoSourceKind? local, CallTrackKind? remote)
    {
        callSurface.SetVideoState(local, remote);
        callStrip.SetVideoState(local, remote);
    }

    internal void ShowCallVideoFrame(CallVideoFrame frame) => callSurface.ShowVideoFrame(frame);

    internal void HideCallUi()
    {
        callBannerHidden = false;
        ResetCallClock();
        callSurface.ResetVideo();
        callStrip.SetVideoCapabilities(false, false);
        callSurface.IsVisible = false;
        callStrip.IsVisible = false;
        callChatId = null;
        shellGrid.IsEnabled = true;
    }

    private void ResetCallClock()
    {
        callClockTimer.Stop();
        callClock.Reset();
        callSurface.SetDuration(TimeSpan.Zero);
        callStrip.SetDuration(TimeSpan.Zero);
    }

    private void UpdateCallClock()
    {
        if (!callClock.IsRunning) return;
        TimeSpan elapsed = callClock.Elapsed;
        callSurface.SetDuration(elapsed);
        callStrip.SetDuration(elapsed);
    }

    private void MinimizeCall()
    {
        if (!callSurface.IsVisible) return;
        callBannerHidden = false;
        callSurface.IsVisible = false;
        callStrip.IsVisible = true;
        shellGrid.IsEnabled = true;
        ProjectLayout();
    }

    internal void RestoreCall()
    {
        if (callChatId is null) return;
        callBannerHidden = false;
        ShowCallSurface();
    }

    private void DismissCallBanner()
    {
        if (!UseCompactCallBanner || callChatId is null) return;
        callBannerHidden = true;
        callStrip.IsVisible = false;
    }

    private void ShowCallUi()
    {
        if (UseCompactCallBanner)
        {
            if (callSurface.IsVisible) return;
            callStrip.IsVisible = !callBannerHidden;
            shellGrid.IsEnabled = true;
            return;
        }
        ShowCallSurface();
    }

    private void ShowCallSurface()
    {
        callStrip.IsVisible = false;
        callSurface.IsVisible = true;
        shellGrid.IsEnabled = false;
    }

    private void CloseTransientCallOverlays()
    {
        if (sheetScrim.IsVisible) CloseSheet();
        if (inspectorOpen) CloseProfile();
    }
}
