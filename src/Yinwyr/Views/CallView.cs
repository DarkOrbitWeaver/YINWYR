using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Yinwyr.Controls;
using Yinwyr.Core.Calls;

namespace Yinwyr.Views;

internal sealed class CallView : UserControl
{
    private readonly TextBlock titleText = new()
    {
        FontSize = 24, FontWeight = FontWeight.SemiBold, Foreground = Palette.Primary,
        TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 360
    };
    private readonly TextBlock statusText = new()
    {
        FontSize = 14, Foreground = Palette.Secondary, TextAlignment = TextAlignment.Center,
        TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center
    };
    private readonly TextBlock stateText = new()
    {
        FontSize = 12.5, Foreground = Palette.Meta, TextAlignment = TextAlignment.Center,
        TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center, MinHeight = 18
    };
    private readonly TextBlock avatarInitial = new()
    {
        FontSize = 44, FontWeight = FontWeight.SemiBold, Foreground = Palette.Primary,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Button minimizeButton;
    private readonly Button muteButton;
    private readonly Button deafenButton;
    private readonly Button endButton;
    private readonly Button acceptButton;
    private readonly Button declineButton;
    private readonly TextBlock muteLabel = ControlLabel("Mute");
    private readonly TextBlock deafenLabel = ControlLabel("Deafen");
    private readonly TextBlock endLabel = ControlLabel("End");
    private readonly TextBlock acceptLabel = ControlLabel("Accept");
    private readonly TextBlock declineLabel = ControlLabel("Decline");
    private readonly StackPanel activeDock = new()
    {
        Orientation = Orientation.Horizontal, Spacing = 22,
        HorizontalAlignment = HorizontalAlignment.Center
    };
    private readonly StackPanel incomingDock = new()
    {
        Orientation = Orientation.Horizontal, Spacing = 28,
        HorizontalAlignment = HorizontalAlignment.Center
    };
    private string messageStatus = "";
    private string diagnostics = "";
    private bool muted;
    private bool deafened;

    internal event Action? MinimizeRequested;
    internal event Action? AcceptRequested;
    internal event Action? DeclineRequested;
    internal event Action? ToggleMuteRequested;
    internal event Action? ToggleDeafenRequested;
    internal event Action? EndRequested;

    internal CallView()
    {
        Background = Palette.Canvas;
        AutomationProperties.SetName(this, "Call");

        minimizeButton = new Button
        {
            Width = 40, Height = 40, Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        minimizeButton.Classes.Add("icon-btn");
        minimizeButton.Content = Icons.Stroke(Icons.ChevronLeft, 19, Palette.Primary);
        AutomationProperties.SetName(minimizeButton, "Minimize call");
        ToolTip.SetTip(minimizeButton, "Minimize call");
        minimizeButton.Click += (_, _) => MinimizeRequested?.Invoke();

        muteButton = CallVisuals.CreateButton(Icons.Mic, "Mute microphone", 52);
        deafenButton = CallVisuals.CreateButton(Icons.Headphones, "Deafen", 52);
        endButton = CallVisuals.CreateButton(Icons.PhoneEnd, "End call", 52, destructive: true);
        acceptButton = CallVisuals.CreateButton(Icons.Phone, "Accept call", 52, selected: true);
        declineButton = CallVisuals.CreateButton(Icons.PhoneEnd, "Decline call", 52, destructive: true);

        muteButton.Click += (_, _) => ToggleMuteRequested?.Invoke();
        deafenButton.Click += (_, _) => ToggleDeafenRequested?.Invoke();
        endButton.Click += (_, _) => EndRequested?.Invoke();
        acceptButton.Click += (_, _) => AcceptRequested?.Invoke();
        declineButton.Click += (_, _) => DeclineRequested?.Invoke();

        activeDock.Children.Add(LabeledControl(muteButton, muteLabel));
        activeDock.Children.Add(LabeledControl(deafenButton, deafenLabel));
        activeDock.Children.Add(LabeledControl(endButton, endLabel));
        incomingDock.Children.Add(LabeledControl(declineButton, declineLabel));
        incomingDock.Children.Add(LabeledControl(acceptButton, acceptLabel));
        incomingDock.IsVisible = false;

        var dockContent = new Grid();
        dockContent.Children.Add(activeDock);
        dockContent.Children.Add(incomingDock);
        var dock = new Border
        {
            Background = Palette.Panel, BorderBrush = Palette.Divider, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(28), Padding = new Thickness(24, 12, 24, 10),
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 24),
            Child = dockContent
        };

        var avatar = new Border
        {
            Width = 128, Height = 128, CornerRadius = new CornerRadius(64),
            Background = Palette.SelectedAvatar, BorderBrush = Palette.AvatarBorder,
            BorderThickness = new Thickness(2), HorizontalAlignment = HorizontalAlignment.Center,
            Child = avatarInitial
        };
        var identityCard = new Border
        {
            Background = Palette.Panel, BorderBrush = Palette.Divider, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(20), Padding = new Thickness(30, 34), Margin = new Thickness(20, 16),
            MinWidth = 300, MaxWidth = 440, HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Spacing = 12, HorizontalAlignment = HorizontalAlignment.Stretch,
                Children = { avatar, titleText, statusText, stateText }
            }
        };
        var stageScroll = new ScrollViewer
        {
            Content = identityCard, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center
        };

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(16, 12, 16, 0)
        };
        header.Children.Add(minimizeButton);

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        root.Children.Add(header);
        Grid.SetRow(stageScroll, 1);
        root.Children.Add(stageScroll);
        Grid.SetRow(dock, 2);
        root.Children.Add(dock);
        Content = root;
    }

    internal void ShowIncoming(string displayName)
    {
        diagnostics = "";
        titleText.Text = DisplayName(displayName);
        statusText.Text = "Incoming voice call";
        messageStatus = "Incoming voice call";
        avatarInitial.Text = Initial(titleText.Text);
        activeDock.IsVisible = false;
        incomingDock.IsVisible = true;
        stateText.Text = "";
    }

    internal void ShowActive(string displayName, CallConnectionState state)
    {
        diagnostics = "";
        titleText.Text = DisplayName(displayName);
        avatarInitial.Text = Initial(titleText.Text);
        activeDock.IsVisible = true;
        incomingDock.IsVisible = false;
        muted = false;
        deafened = false;
        CallVisuals.SetButton(muteButton, Icons.Mic, "Mute microphone", selected: false);
        CallVisuals.SetButton(deafenButton, Icons.Headphones, "Deafen", selected: false);
        muteLabel.Text = "Mute";
        deafenLabel.Text = "Deafen";
        UpdateStateText();
        SetState(state);
    }

    internal void SetState(CallConnectionState state)
    {
        messageStatus = CallVisuals.StatusText(state);
        ApplyStatus();
    }

    internal void SetMuted(bool value)
    {
        muted = value;
        CallVisuals.SetButton(muteButton, value ? Icons.MicOff : Icons.Mic,
            value ? "Unmute microphone" : "Mute microphone", selected: value);
        muteLabel.Text = value ? "Unmute" : "Mute";
        UpdateStateText();
    }

    internal void SetDeafened(bool value)
    {
        deafened = value;
        CallVisuals.SetButton(deafenButton, value ? Icons.HeadphonesOff : Icons.Headphones,
            value ? "Undeafen" : "Deafen", selected: value);
        deafenLabel.Text = value ? "Undeafen" : "Deafen";
        UpdateStateText();
    }

    private void UpdateStateText()
    {
        if (incomingDock.IsVisible)
        {
            stateText.Text = "";
            return;
        }
        if (deafened && muted) stateText.Text = "Deafened · Microphone muted";
        else if (deafened) stateText.Text = "Deafened";
        else if (muted) stateText.Text = "Microphone muted";
        else stateText.Text = "";
    }

    private void ApplyStatus()
    {
        statusText.Text = messageStatus + diagnostics;
    }

#if DEBUG
    internal void DebugSetDiagnostics(int transmitFrames, int receiveFrames, int decryptFailures)
    {
        diagnostics = $" tx={transmitFrames} rx={receiveFrames} fail={decryptFailures}";
        ApplyStatus();
    }
#endif

    private static Control LabeledControl(Button button, TextBlock label)
    {
        return new StackPanel
        {
            Spacing = 7, MinWidth = 72, HorizontalAlignment = HorizontalAlignment.Center,
            Children = { button, label }
        };
    }

    private static TextBlock ControlLabel(string text) => new()
    {
        Text = text, FontSize = 11.5, Foreground = Palette.Secondary,
        HorizontalAlignment = HorizontalAlignment.Stretch, TextAlignment = TextAlignment.Center
    };

    private static string DisplayName(string value) => string.IsNullOrWhiteSpace(value) ? "Call" : value.Trim();

    private static string Initial(string value)
    {
        string trimmed = value.Trim();
        return trimmed.Length == 0 ? "?" : char.ToUpperInvariant(trimmed[0]).ToString();
    }
}

internal sealed class CallStripView : UserControl
{
    private readonly TextBlock titleText = new()
    {
        FontSize = 13.5, FontWeight = FontWeight.SemiBold, Foreground = Palette.Primary,
        TextTrimming = TextTrimming.CharacterEllipsis
    };
    private readonly TextBlock statusText = new()
    {
        FontSize = 11.5, Foreground = Palette.Secondary, TextTrimming = TextTrimming.CharacterEllipsis
    };
    private readonly TextBlock avatarInitial = new()
    {
        FontSize = 13.5, FontWeight = FontWeight.SemiBold, Foreground = Palette.Primary,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Button muteButton;
    private readonly Button deafenButton;
    private readonly Button endButton;
    private readonly Button acceptButton;
    private readonly Button declineButton;
    private readonly StackPanel activeActions = new() { Orientation = Orientation.Horizontal, Spacing = 5 };
    private readonly StackPanel incomingActions = new() { Orientation = Orientation.Horizontal, Spacing = 5 };
    private bool isIncoming;

    internal event Action? RestoreRequested;
    internal event Action? AcceptRequested;
    internal event Action? DeclineRequested;
    internal event Action? ToggleMuteRequested;
    internal event Action? ToggleDeafenRequested;
    internal event Action? EndRequested;

    internal CallStripView()
    {
        muteButton = CallVisuals.CreateButton(Icons.Mic, "Mute microphone", 42);
        deafenButton = CallVisuals.CreateButton(Icons.Headphones, "Deafen", 42);
        endButton = CallVisuals.CreateButton(Icons.PhoneEnd, "End call", 42, destructive: true);
        acceptButton = CallVisuals.CreateButton(Icons.Phone, "Accept call", 42, selected: true);
        declineButton = CallVisuals.CreateButton(Icons.PhoneEnd, "Decline call", 42, destructive: true);
        muteButton.Click += (_, _) => ToggleMuteRequested?.Invoke();
        deafenButton.Click += (_, _) => ToggleDeafenRequested?.Invoke();
        endButton.Click += (_, _) => EndRequested?.Invoke();
        acceptButton.Click += (_, _) => AcceptRequested?.Invoke();
        declineButton.Click += (_, _) => DeclineRequested?.Invoke();

        activeActions.Children.Add(muteButton);
        activeActions.Children.Add(deafenButton);
        activeActions.Children.Add(endButton);
        incomingActions.Children.Add(declineButton);
        incomingActions.Children.Add(acceptButton);
        incomingActions.IsVisible = false;
        var actions = new Grid { VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(activeActions);
        actions.Children.Add(incomingActions);

        var avatar = new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(17),
            Background = Palette.SelectedAvatar, BorderBrush = Palette.AvatarBorder,
            BorderThickness = new Thickness(1), Child = avatarInitial
        };
        var labels = new StackPanel
        {
            Spacing = 0, VerticalAlignment = VerticalAlignment.Center,
            Children = { titleText, statusText }
        };
        var identity = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 9 };
        identity.Children.Add(avatar);
        Grid.SetColumn(labels, 1);
        identity.Children.Add(labels);
        var identityButton = new Button
        {
            Content = identity, Padding = new Thickness(4, 2),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center, MinHeight = 44
        };
        identityButton.Classes.Add("link");
        AutomationProperties.SetName(identityButton, "Return to call");
        ToolTip.SetTip(identityButton, "Return to call");
        identityButton.Click += (_, _) => RestoreRequested?.Invoke();

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        row.Children.Add(identityButton);
        Grid.SetColumn(actions, 1);
        row.Children.Add(actions);
        Content = new Border
        {
            Background = Palette.Inset, BorderBrush = Palette.Divider, BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(12, 6), Child = row
        };
        IsVisible = false;
    }

    internal void ShowIncoming(string displayName)
    {
        isIncoming = true;
        titleText.Text = DisplayName(displayName);
        statusText.Text = "Incoming voice call";
        avatarInitial.Text = Initial(titleText.Text);
        activeActions.IsVisible = false;
        incomingActions.IsVisible = true;
    }

    internal void ShowActive(string displayName, CallConnectionState state)
    {
        isIncoming = false;
        titleText.Text = DisplayName(displayName);
        avatarInitial.Text = Initial(titleText.Text);
        activeActions.IsVisible = true;
        incomingActions.IsVisible = false;
        SetMuted(false);
        SetDeafened(false);
        SetState(state);
    }

    internal void SetState(CallConnectionState state)
    {
        if (!isIncoming) statusText.Text = CallVisuals.StatusText(state);
    }

    internal void SetMuted(bool muted)
    {
        CallVisuals.SetButton(muteButton, muted ? Icons.MicOff : Icons.Mic,
            muted ? "Unmute microphone" : "Mute microphone", selected: muted);
    }

    internal void SetDeafened(bool deafened)
    {
        CallVisuals.SetButton(deafenButton, deafened ? Icons.HeadphonesOff : Icons.Headphones,
            deafened ? "Undeafen" : "Deafen", selected: deafened);
    }

    private static string DisplayName(string value) => string.IsNullOrWhiteSpace(value) ? "Call" : value.Trim();

    private static string Initial(string value)
    {
        string trimmed = value.Trim();
        return trimmed.Length == 0 ? "?" : char.ToUpperInvariant(trimmed[0]).ToString();
    }
}

internal static class CallVisuals
{
    internal static Button CreateButton(string icon, string name, double diameter, bool destructive = false, bool selected = false)
    {
        var button = new Button
        {
            Width = diameter, Height = diameter, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(diameter / 2),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        button.Classes.Add(destructive ? "call-end" : "call-control");
        SetButton(button, icon, name, selected);
        return button;
    }

    internal static void SetButton(Button button, string icon, string name, bool selected)
    {
        double iconSize = button.Width >= 50 ? 22 : 19;
        IBrush color = selected ? Palette.Canvas : Palette.Primary;
        button.Content = Icons.Stroke(icon, iconSize, color);
        if (selected) button.Classes.Add("call-selected");
        else button.Classes.Remove("call-selected");
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
    }

    internal static string StatusText(CallConnectionState state) => state switch
    {
        CallConnectionState.Ringing => "Ringing…",
        CallConnectionState.Connecting => "Connecting…",
        CallConnectionState.Connected => "Connected",
        CallConnectionState.Reconnecting => "Reconnecting…",
        CallConnectionState.Ended => "Call ended",
        CallConnectionState.Failed => "Call failed",
        _ => ""
    };
}