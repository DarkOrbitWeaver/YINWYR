using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Yinwyr.Controls;
using Yinwyr.Core;
using Yinwyr.Core.Calls;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    private readonly StackPanel topOverlayStack = new()
    {
        Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(16, 12, 16, 0)
    };
    private readonly Border callBanner = new();
    private readonly TextBlock callTitle = new();
    private readonly TextBlock callStatus = new();
    private readonly Button callAcceptButton = new();
    private readonly Button callDeclineButton = new();
    private readonly Button callMuteButton = new();
    private readonly Button callHangUpButton = new();
    private string? callBannerChatId;
    private string callStatusBase = "";

    internal event Action<string>? StartCallRequested;
    internal event Action<string>? AcceptCallRequested;
    internal event Action<string>? DeclineCallRequested;
    internal event Action? ToggleCallMuteRequested;
    internal event Action? HangUpCallRequested;
    internal bool CallBannerVisible => callBanner.IsVisible;

    private void InitializeCallBanner()
    {
        ConfigureCallButton(callAcceptButton, Icons.Phone, "Accept call", PrimaryBrush);
        ConfigureCallButton(callDeclineButton, Icons.PhoneEnd, "Decline call", Palette.ErrorText);
        ConfigureCallButton(callMuteButton, Icons.Mic, "Mute microphone", PrimaryBrush);
        ConfigureCallButton(callHangUpButton, Icons.PhoneEnd, "End call", Palette.ErrorText);
        callAcceptButton.Click += (_, _) => { if (callBannerChatId is not null) AcceptCallRequested?.Invoke(callBannerChatId); };
        callDeclineButton.Click += (_, _) => { if (callBannerChatId is not null) DeclineCallRequested?.Invoke(callBannerChatId); };
        callMuteButton.Click += (_, _) => ToggleCallMuteRequested?.Invoke();
        callHangUpButton.Click += (_, _) => HangUpCallRequested?.Invoke();

        callTitle.FontSize = 14;
        callTitle.FontWeight = FontWeight.SemiBold;
        callTitle.Foreground = PrimaryBrush;
        callTitle.TextTrimming = TextTrimming.CharacterEllipsis;
        callStatus.FontSize = 12;
        callStatus.Foreground = SecondaryBrush;

        var labels = new StackPanel
        {
            Spacing = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { callTitle, callStatus }
        };
        var icon = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(18),
            Background = Palette.Hover,
            BorderBrush = Palette.Stroke,
            BorderThickness = new Thickness(1),
            Child = Icons.Stroke(Icons.Phone, 17, PrimaryBrush),
            VerticalAlignment = VerticalAlignment.Center
        };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { callAcceptButton, callDeclineButton, callMuteButton, callHangUpButton }
        };
        var layout = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 10,
            Children = { icon, labels, actions }
        };
        Grid.SetColumn(labels, 1);
        Grid.SetColumn(actions, 2);

        callBanner.Child = layout;
        callBanner.Background = RaisedBrush;
        callBanner.BorderBrush = StrokeBrush;
        callBanner.BorderThickness = new Thickness(1);
        callBanner.CornerRadius = new CornerRadius(14);
        callBanner.Padding = new Thickness(10, 8, 8, 8);
        callBanner.Margin = new Thickness(0);
        callBanner.MaxWidth = 500;
        callBanner.HorizontalAlignment = HorizontalAlignment.Center;
        callBanner.VerticalAlignment = VerticalAlignment.Top;
        callBanner.IsVisible = false;
        AutomationProperties.SetName(callBanner, "Call");
        AutomationProperties.SetHelpText(callBanner, "");
    }

    private void ConfigureCallButton(Button button, string icon, string name, IBrush brush)
    {
        button.Width = 38;
        button.Height = 38;
        button.Classes.Add("icon-btn");
        button.Content = Icons.Stroke(icon, 18, brush);
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
    }

    internal void SetCallsAvailable(bool available)
    {
        bool allowed = available && AccountAvailability.CanUseCalls;
        chatPane.SetCallAccess(allowed);
        inspectorPane.SetCallAccess(allowed);
        if (!allowed) HideCallBanner();
    }

    internal void ShowIncomingCall(string chatId, string displayName)
    {
        callBannerChatId = chatId;
        callTitle.Text = displayName;
        callStatusBase = "Incoming voice call";
        callStatus.Text = callStatusBase;
        callAcceptButton.IsVisible = true;
        callDeclineButton.IsVisible = true;
        callMuteButton.IsVisible = false;
        callHangUpButton.IsVisible = false;
        callBanner.IsVisible = true;
    }

    internal void ShowOutgoingCall(string chatId, string displayName, CallConnectionState state)
    {
        callBannerChatId = chatId;
        callTitle.Text = displayName;
        callStatusBase = CallStatusText(state);
        callStatus.Text = callStatusBase;
        callAcceptButton.IsVisible = false;
        callDeclineButton.IsVisible = false;
        callMuteButton.IsVisible = true;
        callHangUpButton.IsVisible = true;
        SetCallMuted(false);
        callBanner.IsVisible = true;
    }

    internal void SetCallState(string chatId, CallConnectionState state)
    {
        if (!callBanner.IsVisible || callBannerChatId != chatId) return;
        callStatusBase = CallStatusText(state);
        callStatus.Text = callStatusBase;
    }

    internal void SetCallMuted(bool muted)
    {
        string name = muted ? "Unmute microphone" : "Mute microphone";
        callMuteButton.Content = Icons.Stroke(muted ? Icons.MicOff : Icons.Mic, 18, PrimaryBrush);
        AutomationProperties.SetName(callMuteButton, name);
        ToolTip.SetTip(callMuteButton, name);
    }

    internal void HideCallBanner()
    {
        callBanner.IsVisible = false;
        callBannerChatId = null;
        callTitle.Text = "";
        callStatusBase = "";
        callStatus.Text = "";
    }

    private static string CallStatusText(CallConnectionState state) => state switch
    {
        CallConnectionState.Ringing => "Ringing...",
        CallConnectionState.Connecting => "Connecting...",
        CallConnectionState.Connected => "Connected",
        CallConnectionState.Reconnecting => "Reconnecting...",
        CallConnectionState.Ended => "Call ended",
        CallConnectionState.Failed => "Call failed",
        _ => ""
    };
}
