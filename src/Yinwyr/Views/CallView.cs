using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Yinwyr.Controls;
using Yinwyr.Core.Calls;
using Yinwyr.Core.Platform;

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

    private readonly Image videoImage = new()
    {
        Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
    };
    private readonly Border avatar;
    private readonly Border identityCard;
    private readonly Border videoHost;
    private readonly Border visualStatusPill;
    private readonly TextBlock visualStatusText;
    private readonly Border dock;
    private readonly Button minimizeButton;
    private readonly Button videoFitButton;
    private bool videoFill;
    private readonly Avalonia.Threading.DispatcherTimer dockHideTimer;
    private readonly Button cameraButton;
    private readonly Button screenButton;
    private readonly Button muteButton;
    private readonly Button deafenButton;
    private readonly Button endButton;
    private readonly Button acceptButton;
    private readonly Button declineButton;
    private readonly TextBlock cameraLabel = ControlLabel("Video");
    private readonly TextBlock screenLabel = ControlLabel("Share");
    private readonly TextBlock muteLabel = ControlLabel("Mute");
    private readonly TextBlock deafenLabel = ControlLabel("Deafen");
    private readonly TextBlock endLabel = ControlLabel("End");
    private readonly TextBlock acceptLabel = ControlLabel("Answer");
    private readonly TextBlock declineLabel = ControlLabel("Decline");
    private readonly StackPanel cameraSlot;
    private readonly StackPanel screenSlot;
    private readonly StackPanel activeDock = new()
    {
        Orientation = Orientation.Horizontal, Spacing = 14,
        HorizontalAlignment = HorizontalAlignment.Center
    };
    private readonly StackPanel incomingDock = new()
    {
        Orientation = Orientation.Horizontal, Spacing = 28,
        HorizontalAlignment = HorizontalAlignment.Center
    };
    private WriteableBitmap? videoBitmap;
    private CallVideoFrameKind? shownVideoKind;
    private CallVideoSourceKind? localVideoKind;
    private CallTrackKind? remoteVideoKind;
    private string displayName = "Call";
    private string messageStatus = "";
    private string durationText = "";

    private bool muted;
    private bool deafened;
    private bool compact;
    private bool compactLayoutSet;

    internal event Action? MinimizeRequested;
    internal event Action? AcceptRequested;
    internal event Action? DeclineRequested;
    internal event Action? ToggleMuteRequested;
    internal event Action? ToggleDeafenRequested;
    internal event Action? ToggleCameraRequested;
    internal event Action? ToggleScreenShareRequested;
    internal event Action? EndRequested;

    internal CallView()
    {
        Background = Palette.Canvas;
        AutomationProperties.SetName(this, "Call");
        visualStatusText = new TextBlock
        {
            FontSize = 13, FontWeight = FontWeight.Medium, Foreground = Palette.Primary,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 280
        };
        visualStatusPill = new Border
        {
            IsVisible = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(18, 14, 0, 0), Padding = new Thickness(12, 6),
            CornerRadius = new CornerRadius(16),
            Background = Palette.Overlay,
            BorderBrush = Palette.Divider, BorderThickness = new Thickness(1), Child = visualStatusText
        };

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

        videoFitButton = new Button
        {
            Content = "Fill",
            IsVisible = false,
            MinHeight = 36,
            Padding = new Thickness(12, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        videoFitButton.Classes.Add("secondary");
        AutomationProperties.SetName(videoFitButton, "Toggle video fill");
        ToolTip.SetTip(videoFitButton, "Switch between Fit and Fill");
        videoFitButton.Click += (_, _) =>
        {
            if (videoHost is null) return;
            videoFill = !videoFill;
            videoImage.Stretch = videoFill ? Stretch.UniformToFill : Stretch.Uniform;
            videoFitButton.Content = videoFill ? "Fit" : "Fill";
            videoHost.MaxWidth = videoFill ? double.PositiveInfinity : 860;
            videoHost.MaxHeight = videoFill ? double.PositiveInfinity : 440;
            videoHost.HorizontalAlignment = videoFill ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
            videoHost.VerticalAlignment = videoFill ? VerticalAlignment.Stretch : VerticalAlignment.Center;
            RevealDock();
        };

        dockHideTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
        dockHideTimer.Tick += (_, _) =>
        {
            dockHideTimer.Stop();
            if (videoHost is not null && dock is not null && videoHost.IsVisible && !incomingDock.IsVisible)
            {
                dock.Opacity = 0.0;
                dock.IsHitTestVisible = false;
            }
        };

        cameraButton = CallVisuals.CreateButton(Icons.Video, "Turn camera on", 52);
        screenButton = CallVisuals.CreateButton(Icons.Monitor, "Share screen", 52);
        muteButton = CallVisuals.CreateButton(Icons.Mic, "Mute microphone", 52);
        deafenButton = CallVisuals.CreateButton(Icons.Headphones, "Deafen", 52);
        endButton = CallVisuals.CreateButton(Icons.PhoneEnd, "End call", 52, destructive: true);
        acceptButton = CallVisuals.CreateButton(Icons.Phone, "Answer call", 52, selected: true);
        declineButton = CallVisuals.CreateButton(Icons.PhoneEnd, "Decline call", 52, destructive: true);

        cameraButton.Click += (_, _) => ToggleCameraRequested?.Invoke();
        screenButton.Click += (_, _) => ToggleScreenShareRequested?.Invoke();
        muteButton.Click += (_, _) => ToggleMuteRequested?.Invoke();
        deafenButton.Click += (_, _) => ToggleDeafenRequested?.Invoke();
        endButton.Click += (_, _) => EndRequested?.Invoke();
        acceptButton.Click += (_, _) => AcceptRequested?.Invoke();
        declineButton.Click += (_, _) => DeclineRequested?.Invoke();

        cameraSlot = LabeledControl(cameraButton, cameraLabel);
        screenSlot = LabeledControl(screenButton, screenLabel);
        cameraSlot.IsVisible = false;
        screenSlot.IsVisible = false;
        activeDock.Children.Add(cameraSlot);
        activeDock.Children.Add(screenSlot);
        activeDock.Children.Add(LabeledControl(muteButton, muteLabel));
        activeDock.Children.Add(LabeledControl(deafenButton, deafenLabel));
        activeDock.Children.Add(LabeledControl(endButton, endLabel));
        incomingDock.Children.Add(LabeledControl(declineButton, declineLabel));
        incomingDock.Children.Add(LabeledControl(acceptButton, acceptLabel));
        incomingDock.IsVisible = false;

        var dockContent = new Grid();
        dockContent.Children.Add(activeDock);
        dockContent.Children.Add(incomingDock);
        dock = new Border
        {
            Background = Palette.Panel, BorderBrush = Palette.Divider, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(28), Padding = new Thickness(20, 12, 20, 10),
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 24),
            Child = dockContent
        };

        avatar = new Border
        {
            Width = 128, Height = 128, CornerRadius = new CornerRadius(64),
            Background = Palette.SelectedAvatar, BorderBrush = Palette.AvatarBorder,
            BorderThickness = new Thickness(2), HorizontalAlignment = HorizontalAlignment.Center,
            Child = avatarInitial
        };
        identityCard = new Border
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
        videoHost = new Border
        {
            Background = Palette.Panel, BorderBrush = Palette.Divider, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16), Margin = new Thickness(16), Padding = new Thickness(2),
            MaxWidth = 860, MaxHeight = 440, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, ClipToBounds = true, IsVisible = false, Child = videoImage
        };
        var stageContent = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center
        };
        stageContent.Children.Add(identityCard);
        stageContent.Children.Add(videoHost);
        var stageScroll = new ScrollViewer
        {
            Content = stageContent, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = OperatingSystem.IsAndroid() ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center
        };

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(16, 12, 16, 0) };
        header.Children.Add(minimizeButton);
        Grid.SetColumn(videoFitButton, 2);
        header.Children.Add(videoFitButton);

        var stageLayer = new Grid();
        stageLayer.Children.Add(stageScroll);
        stageLayer.Children.Add(visualStatusPill);
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        root.Children.Add(header);
        Grid.SetRow(stageLayer, 1);
        root.Children.Add(stageLayer);
        Grid.SetRow(dock, 2);
        root.Children.Add(dock);
        Content = root;
        PointerMoved += (_, _) => RevealDock();
        PointerPressed += (_, _) => RevealDock();
        SizeChanged += (_, e) => SetCompact(e.NewSize.Width < 480);
    }

    private void RevealDock()
    {
        dock.Opacity = 1.0;
        dock.IsHitTestVisible = true;
        dockHideTimer.Stop();
        if (videoHost.IsVisible && !incomingDock.IsVisible)
            dockHideTimer.Start();
    }

    private void SetAvatarIdentity(string? identity)
    {
        avatar.Background = AvatarVisual.Background(identity);
        avatarInitial.Foreground = AvatarVisual.Foreground(identity);
    }

    internal void ShowIncoming(string displayName, string? identity = null)
    {
        this.displayName = DisplayName(displayName);
        titleText.Text = this.displayName;
        SetAvatarIdentity(identity);
        statusText.Text = "Incoming voice call";
        messageStatus = "Incoming voice call";
        durationText = "";
        avatarInitial.Text = Initial(titleText.Text);
        activeDock.IsVisible = false;
        incomingDock.IsVisible = true;
        stateText.Text = "";
        ResetVideo();
        UpdateVisualStatus();
    }

    internal void ShowActive(string displayName, CallConnectionState state, string? identity = null)
    {
        this.displayName = DisplayName(displayName);
        titleText.Text = this.displayName;
        SetAvatarIdentity(identity);
        durationText = "";
        avatarInitial.Text = Initial(titleText.Text);
        activeDock.IsVisible = true;
        incomingDock.IsVisible = false;
        muted = false;
        deafened = false;
        CallVisuals.SetButton(muteButton, Icons.Mic, "Mute microphone", selected: false);
        CallVisuals.SetButton(deafenButton, Icons.Headphones, "Deafen", selected: false);
        CallVisuals.SetButton(cameraButton, Icons.Video, "Turn camera on", selected: false);
        CallVisuals.SetButton(screenButton, Icons.Monitor, "Share screen", selected: false);
        cameraLabel.Text = "Video";
        screenLabel.Text = "Share";
        muteLabel.Text = "Mute";
        deafenLabel.Text = "Deafen";
        ResetVideo();
        UpdateStateText();
        SetState(state);
    }

    internal void SetState(CallConnectionState state)
    {
        messageStatus = CallVisuals.StatusText(state);
        ApplyStatus();
    }

    internal void SetDuration(TimeSpan elapsed)
    {
        durationText = elapsed > TimeSpan.Zero ? CallVisuals.FormatDuration(elapsed) : "";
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

    internal void SetVideoCapabilities(bool camera, bool screen)
    {
        cameraSlot.IsVisible = camera;
        screenSlot.IsVisible = screen;
    }

    internal void SetVideoState(CallVideoSourceKind? local, CallTrackKind? remote)
    {
        localVideoKind = local;
        remoteVideoKind = remote;
        bool cameraOn = local == CallVideoSourceKind.Camera;
        bool screenOn = local == CallVideoSourceKind.Screen;
        CallVisuals.SetButton(cameraButton, Icons.Video, cameraOn ? "Turn camera off" : "Turn camera on", selected: cameraOn);
        CallVisuals.SetButton(screenButton, Icons.Monitor, screenOn ? "Stop sharing" : "Share screen", selected: screenOn);
        cameraLabel.Text = cameraOn ? "Stop video" : "Video";
        screenLabel.Text = screenOn ? "Stop sharing" : "Share";
        if (remote is null && shownVideoKind is CallVideoFrameKind.RemoteCamera or CallVideoFrameKind.RemoteScreen)
            ClearVideoSurface();
        if (local is null && remote is null)
            ClearVideoSurface();
    }

    internal void ShowVideoFrame(CallVideoFrame frame)
    {
        if (frame.Kind == CallVideoFrameKind.LocalPreview)
        {
            if (localVideoKind is null || remoteVideoKind is not null) return;
        }
        else
        {
            if (remoteVideoKind is null) return;
        }
        if (frame.Width <= 0 || frame.Height <= 0 || frame.BgraPixels.Length < frame.Width * frame.Height * 4) return;
        var size = new PixelSize(frame.Width, frame.Height);
        if (videoBitmap is null || videoBitmap.PixelSize != size)
        {
            videoBitmap?.Dispose();
            videoBitmap = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            videoImage.Source = videoBitmap;
        }
        using (ILockedFramebuffer locked = videoBitmap.Lock())
        {
            int rowBytes = frame.Width * 4;
            for (int y = 0; y < frame.Height; y++)
                Marshal.Copy(frame.BgraPixels, y * rowBytes, IntPtr.Add(locked.Address, y * locked.RowBytes), rowBytes);
        }
        shownVideoKind = frame.Kind;
        identityCard.IsVisible = false;
        videoHost.IsVisible = true;
        videoImage.InvalidateVisual();
        UpdateVisualStatus();
    }

    internal void ResetVideo()
    {
        ClearVideoSurface();
        localVideoKind = null;
        remoteVideoKind = null;
        SetVideoCapabilities(false, false);
        CallVisuals.SetButton(cameraButton, Icons.Video, "Turn camera on", selected: false);
        CallVisuals.SetButton(screenButton, Icons.Monitor, "Share screen", selected: false);
        cameraLabel.Text = "Video";
        screenLabel.Text = "Share";
    }

    private void ClearVideoSurface()
    {
        shownVideoKind = null;
        videoHost.IsVisible = false;
        identityCard.IsVisible = true;
        videoImage.Source = null;
        videoBitmap?.Dispose();
        videoBitmap = null;
        UpdateVisualStatus();
    }

    private void SetCompact(bool value)
    {
        if (compactLayoutSet && compact == value) return;
        compactLayoutSet = true;
        compact = value;
        activeDock.Spacing = compact ? 8 : 14;
        dock.Padding = compact ? new Thickness(14, 10, 14, 8) : new Thickness(20, 12, 20, 10);
        double slotMinWidth = compact ? 52 : 72;
        foreach (var child in activeDock.Children)
            if (child is StackPanel slot) slot.MinWidth = slotMinWidth;
        cameraLabel.IsVisible = !compact;
        screenLabel.IsVisible = !compact;
        muteLabel.IsVisible = !compact;
        deafenLabel.IsVisible = !compact;
        endLabel.IsVisible = !compact;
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
        string time = string.IsNullOrEmpty(durationText) ? "" : " · " + durationText;
        statusText.Text = messageStatus + time;
        UpdateVisualStatus();
    }

    private void UpdateVisualStatus()
    {
        bool visible = videoHost?.IsVisible == true;
        if (videoFitButton is not null)
        {
            videoFitButton.IsVisible = visible;
            if (!visible)
            {
                videoFill = false;
                videoImage.Stretch = Stretch.Uniform;
                videoFitButton.Content = "Fill";
                if (videoHost is not null)
                {
                    videoHost.MaxWidth = 860;
                    videoHost.MaxHeight = 440;
                    videoHost.HorizontalAlignment = HorizontalAlignment.Center;
                    videoHost.VerticalAlignment = VerticalAlignment.Center;
                }
                dockHideTimer?.Stop();
                if (dock is not null)
                {
                    dock.Opacity = 1.0;
                    dock.IsHitTestVisible = true;
                }
            }
            else if (!incomingDock.IsVisible)
            {
                RevealDock();
            }
        }
        if (visualStatusPill is null) return;
        visualStatusPill.IsVisible = visible;
        if (!visible) return;
        string status = string.IsNullOrWhiteSpace(statusText.Text) ? "" : $" · {statusText.Text}";
        visualStatusText.Text = $"{displayName}{status}";
    }

#if DEBUG
    internal void DebugSetDiagnostics(int transmitFrames, int receiveFrames, int decryptFailures) =>
        System.Diagnostics.Trace.TraceInformation(
            $"Call diagnostics: tx={transmitFrames} rx={receiveFrames} fail={decryptFailures}");
#endif

    private static StackPanel LabeledControl(Button button, TextBlock label)
    {
        button.HorizontalAlignment = HorizontalAlignment.Center;
        label.HorizontalAlignment = HorizontalAlignment.Center;
        return new StackPanel
        {
            Spacing = 7, MinWidth = 72, HorizontalAlignment = HorizontalAlignment.Center,
            Children = { button, label }
        };
    }

    private static TextBlock ControlLabel(string text) => new()
    {
        Text = text, FontSize = 11.5, Foreground = Palette.Secondary,
        HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center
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
    private readonly Button cameraButton;
    private readonly Button screenButton;
    private readonly Button muteButton;
    private readonly Button deafenButton;
    private readonly Button endButton;
    private readonly Button acceptButton;
    private readonly Button declineButton;
    private readonly StackPanel activeActions = new() { Orientation = Orientation.Horizontal, Spacing = 5 };
    private readonly StackPanel incomingActions = new() { Orientation = Orientation.Horizontal, Spacing = 5 };
    private readonly Border avatar;
    private string displayName = "Call";
    private string baseStatus = "";
    private string durationText = "";
    private bool isIncoming;
    private readonly bool topBanner;

    internal event Action? RestoreRequested;
    internal event Action? DismissRequested;
    internal event Action? AcceptRequested;
    internal event Action? DeclineRequested;
    internal event Action? ToggleMuteRequested;
    internal event Action? ToggleDeafenRequested;
    internal event Action? ToggleCameraRequested;
    internal event Action? ToggleScreenShareRequested;
    internal event Action? EndRequested;

    internal CallStripView(bool topBanner = false)
    {
        this.topBanner = topBanner;
        double buttonSize = topBanner ? 48 : 42;
        if (topBanner)
        {
            titleText.FontSize = 15.5;
            statusText.FontSize = 12.5;
            avatarInitial.FontSize = 15;
        }
        cameraButton = CallVisuals.CreateButton(Icons.Video, "Turn camera on", buttonSize);
        screenButton = CallVisuals.CreateButton(Icons.Monitor, "Share screen", buttonSize);
        muteButton = CallVisuals.CreateButton(Icons.Mic, "Mute microphone", buttonSize);
        deafenButton = CallVisuals.CreateButton(Icons.Headphones, "Deafen", buttonSize);
        endButton = CallVisuals.CreateButton(Icons.PhoneEnd, "End call", buttonSize, destructive: true);
        acceptButton = CallVisuals.CreateButton(Icons.Phone, "Answer call", buttonSize, selected: true);
        declineButton = CallVisuals.CreateButton(Icons.PhoneEnd, "Decline call", buttonSize, destructive: true);
        cameraButton.Click += (_, _) => ToggleCameraRequested?.Invoke();
        screenButton.Click += (_, _) => ToggleScreenShareRequested?.Invoke();
        muteButton.Click += (_, _) => ToggleMuteRequested?.Invoke();
        deafenButton.Click += (_, _) => ToggleDeafenRequested?.Invoke();
        endButton.Click += (_, _) => EndRequested?.Invoke();
        acceptButton.Click += (_, _) => AcceptRequested?.Invoke();
        declineButton.Click += (_, _) => DeclineRequested?.Invoke();

        activeActions.Children.Add(cameraButton);
        activeActions.Children.Add(screenButton);
        activeActions.Children.Add(muteButton);
        activeActions.Children.Add(deafenButton);
        activeActions.Children.Add(endButton);
        incomingActions.Children.Add(declineButton);
        incomingActions.Children.Add(acceptButton);
        incomingActions.IsVisible = false;
        var actions = new Grid { VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(activeActions);
        actions.Children.Add(incomingActions);

        avatar = new Border
        {
            Width = topBanner ? 40 : 34, Height = topBanner ? 40 : 34,
            CornerRadius = new CornerRadius(topBanner ? 20 : 17),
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
        identity.Margin = new Thickness(4, 2);
        AutomationProperties.SetName(identity, "Call");
        var identityButton = new Button
        {
            Content = identity, Padding = new Thickness(4, 2),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center, MinHeight = topBanner ? 48 : 44
        };
        identityButton.Classes.Add("link");
        AutomationProperties.SetName(identityButton, "Return to call");
        ToolTip.SetTip(identityButton, "Return to call");
        identityButton.Click += (_, _) => RestoreRequested?.Invoke();

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        row.Children.Add(identityButton);
        Grid.SetColumn(actions, 1);
        row.Children.Add(actions);
        var content = new Grid();
        if (topBanner)
        {
            content.RowDefinitions = new RowDefinitions("Auto,Auto");
            content.Children.Add(new Border
            {
                Width = 30, Height = 3, CornerRadius = new CornerRadius(2),
                Background = Palette.Stroke, Opacity = 0.7,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 5, 0, 0)
            });
            Grid.SetRow(row, 1);
        }
        content.Children.Add(row);
        var host = new Border
        {
            Background = topBanner ? Palette.Panel : Palette.Inset,
            BorderBrush = Palette.Divider,
            BorderThickness = topBanner ? new Thickness(0, 0, 0, 1) : new Thickness(0, 1, 0, 0),
            Padding = topBanner ? new Thickness(12, 2, 12, 8) : new Thickness(12, 6),
            Child = content
        };
        Content = host;
        if (topBanner) BindSwipeDismiss(host);
        IsVisible = false;
    }

    private void BindSwipeDismiss(Border host)
    {
        IPointer? pointer = null;
        Point start = default;
        TranslateTransform? drag = null;

        void Reset()
        {
            pointer = null;
            if (drag is not null && ReferenceEquals(host.RenderTransform, drag)) host.RenderTransform = null;
            drag = null;
        }

        host.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (pointer is not null || e.Pointer.Type != PointerType.Touch) return;
            pointer = e.Pointer;
            start = e.GetPosition(this);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        host.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            if (e.Pointer != pointer) return;
            Point point = e.GetPosition(this);
            double lift = start.Y - point.Y;
            if (drag is null)
            {
                if (lift < 12 || lift <= Math.Abs(point.X - start.X)) return;
                e.Pointer.Capture(host);
                host.RenderTransform = drag = new TranslateTransform();
            }
            drag!.Y = -Math.Min(lift, 44);
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        host.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (e.Pointer != pointer) return;
            double lift = start.Y - e.GetPosition(this).Y;
            bool dragged = drag is not null;
            Reset();
            if (!dragged) return;
            e.Pointer.Capture(null);
            e.Handled = true;
            if (lift >= 32) DismissRequested?.Invoke();
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        host.PointerCaptureLost += (_, e) => { if (e.Pointer.Captured != host) Reset(); };
        host.DetachedFromVisualTree += (_, _) => Reset();
    }

    private void SetAvatarIdentity(string? identity)
    {
        avatar.Background = AvatarVisual.Background(identity);
        avatarInitial.Foreground = AvatarVisual.Foreground(identity);
    }

    internal void ShowIncoming(string displayName, string? identity = null)
    {
        isIncoming = true;
        SetAvatarIdentity(identity);
        this.displayName = DisplayName(displayName);
        titleText.Text = this.displayName;
        baseStatus = "Incoming voice call";
        durationText = "";
        UpdateStatus();
        avatarInitial.Text = Initial(titleText.Text);
        activeActions.IsVisible = false;
        incomingActions.IsVisible = true;
        SetVideoCapabilities(false, false);
    }

    internal void ShowActive(string displayName, CallConnectionState state, string? identity = null)
    {
        isIncoming = false;
        SetAvatarIdentity(identity);
        this.displayName = DisplayName(displayName);
        titleText.Text = this.displayName;
        avatarInitial.Text = Initial(titleText.Text);
        activeActions.IsVisible = true;
        incomingActions.IsVisible = false;
        durationText = "";
        SetMuted(false);
        SetDeafened(false);
        SetState(state);
    }

    internal void SetState(CallConnectionState state)
    {
        if (isIncoming) return;
        baseStatus = CallVisuals.StatusText(state);
        UpdateStatus();
    }

    internal void SetDuration(TimeSpan elapsed)
    {
        durationText = !isIncoming && elapsed > TimeSpan.Zero ? CallVisuals.FormatDuration(elapsed) : "";
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        string time = string.IsNullOrEmpty(durationText) ? "" : " · " + durationText;
        statusText.Text = baseStatus + time;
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

    internal void SetVideoCapabilities(bool camera, bool screen)
    {
        if (cameraButton.IsVisible != camera) cameraButton.IsVisible = camera;
        if (screenButton.IsVisible != screen) screenButton.IsVisible = screen;
        if (!camera)
            CallVisuals.SetButton(cameraButton, Icons.Video, "Turn camera on", selected: false);
        if (!screen)
            CallVisuals.SetButton(screenButton, Icons.Monitor, "Share screen", selected: false);
    }

    internal void SetVideoState(CallVideoSourceKind? local, CallTrackKind? remote)
    {
        bool cameraOn = local == CallVideoSourceKind.Camera;
        bool screenOn = local == CallVideoSourceKind.Screen;
        CallVisuals.SetButton(cameraButton, Icons.Video, cameraOn ? "Turn camera off" : "Turn camera on", selected: cameraOn);
        CallVisuals.SetButton(screenButton, Icons.Monitor, screenOn ? "Stop sharing" : "Share screen", selected: screenOn);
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
            HorizontalAlignment = HorizontalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        button.Classes.Add(destructive ? "call-end" : "call-control");
        SetButton(button, icon, name, selected);
        return button;
    }

    internal static Button CreateSquareButton(string icon, string name, Action onClick, double size = 48)
    {
        var button = new Button
        {
            Width = size, Height = size, MinWidth = size, MinHeight = size, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(14),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        button.Classes.Add("call-control");
        SetButton(button, icon, name, selected: false);
        button.Click += (_, _) => onClick();
        return button;
    }

    internal static Button CreateSimpleButton(string icon, string name, Action onClick, double size = 40)
    {
        var button = new Button
        {
            Width = size, Height = size, MinWidth = size, MinHeight = size, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8), Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent, BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        button.Classes.Add("icon-btn");
        button.Content = Icons.Stroke(icon, 20, Palette.Secondary);
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
        button.Click += (_, _) => onClick();
        return button;
    }

    internal static void SetButton(Button button, string icon, string name, bool selected)
    {
        double iconSize = button.Width >= 48 ? 22 : 19;
        IBrush color = button.Classes.Contains("call-end")
            ? Brushes.White
            : selected ? Palette.Canvas : Palette.Primary;
        button.Content = Icons.Stroke(icon, iconSize, color);
        if (selected) button.Classes.Add("call-selected");
        else button.Classes.Remove("call-selected");
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
    }

    internal static string FormatDuration(TimeSpan elapsed) =>
        elapsed.TotalHours >= 1
            ? $"{(int)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
            : $"{elapsed.Minutes}:{elapsed.Seconds:00}";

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
