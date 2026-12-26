using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Yinwyr.Controls;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public enum MediaRepeatMode
{
    Off,
    All,
    One
}

public sealed partial class AppShellView
{
    private readonly Border mediaBar = new();
    private readonly Grid chatMediaBarHost = new();
    private Panel? mediaBarHost;
    private readonly Border mediaPlayerOverlay = new();
    private readonly Border mediaPlayerCard = new();
    private readonly TextBlock mediaTitle = new();
    private readonly TextBlock mediaTime = new();
    private readonly TextBlock fullMediaTitle = new();
    private readonly TextBlock fullMediaDetail = new();
    private readonly TextBlock fullMediaElapsed = new();
    private readonly TextBlock fullMediaDuration = new();
    private readonly TextBlock mediaRateText = new();
    private readonly TextBlock fullMediaRateText = new();
    private Button mediaPreviousButton = new();
    private Button mediaPlayPauseButton = new();
    private Button mediaNextButton = new();
    private Button mediaSpeedButton = new();
    private Button mediaRepeatButton = new();
    private Button mediaCloseButton = new();
    private Button fullMediaPreviousButton = new();
    private Button fullMediaPlayPauseButton = new();
    private Button fullMediaNextButton = new();
    private Button fullMediaSpeedButton = new();
    private Button fullMediaRepeatButton = new();
    private Button fullMediaCloseButton = new();
    private readonly Border mediaSeekSurface = new();
    private readonly Border mediaSeekThumb = new();
    private readonly Grid mediaTrack = new();
    private readonly Border mediaPlaybackFill = new();
    private readonly ScaleTransform mediaTrackScale = new(1, 0.5);
    private readonly ScaleTransform mediaPlaybackScale = new(0, 1);
    private readonly TranslateTransform mediaThumbOffset = new();
    private readonly Transitions mediaPositionTransitions = new()
    {
        new DoubleTransition
        {
            Property = ScaleTransform.ScaleXProperty,
            Duration = TimeSpan.FromMilliseconds(250),
            Easing = new LinearEasing()
        }
    };
    private readonly Transitions mediaTrackTransitions = new()
    {
        new DoubleTransition
        {
            Property = ScaleTransform.ScaleYProperty,
            Duration = MotionPrefs.Hover(false),
            Easing = new CubicEaseOut()
        }
    };
    private readonly Image mediaBarArtwork = new() { Stretch = Stretch.UniformToFill, IsVisible = false };

    private readonly ContentControl mediaBarTransportIcon = new();
    private IPointer? mediaSeekPointer;
    private bool mediaSeekHovered;
    private bool mediaSeekable;
    private double mediaSeekPreviewRatio;
    private double mediaTotalSeconds;
    private TimeSpan mediaPositionShown;
    private readonly Slider fullMediaSeek = new();
    private readonly Slider mediaVolumeSlider = new();
    private readonly Slider fullMediaVolumeSlider = new();
    private Border mediaVolumeHost = new();
    private Border fullMediaVolumeHost = new();
    private readonly ProgressBar mediaProgress = new();
    private readonly ProgressBar fullMediaLoadingBar = new();
    private ItemsControl mediaQueueList = new();
    private string? mediaQueueChatId;
    private ScrollViewer fullMediaBodyScroll = new();
    private Border fullMediaQueuePanel = new() { IsVisible = false };
    private Button fullMediaQueueButton = new();
    private Button fullMediaTopBackButton = new();
    private IReadOnlyList<AudioPlaybackItem> mediaQueueItems = [];
    private int mediaQueueIndex;
    private Button mediaIdentityButton = new();
    private Image fullMediaArtwork = new() { Stretch = Stretch.UniformToFill, IsVisible = false };
    private Border fullMediaCover = new();
    private ContentControl fullMediaCoverFallback = new();
    private WriteableBitmap? mediaArtwork;
    private bool mediaPlaybackAvailable;
    private bool mediaLoading;
    private bool mediaFailed;
    private bool mediaWasPlaying;
    private bool mediaTrackExpanded;
    private bool mediaHasPrevious;
    private bool mediaHasNext;
    private MediaRepeatMode mediaRepeat = MediaRepeatMode.Off;
    private bool updatingMediaSeek;
    private bool mediaSeekInteracting;
    private bool updatingMediaVolume;
    private double mediaRate = 1;
    private double mediaVolume = 1;
    private string? mediaChatEventId;
    private long mediaChatPositionSecond = -1;
    private long mediaChatDurationSecond = -1;
    private bool mediaChatPlaying;

    internal bool MediaBarVisible => mediaBar.IsVisible;
    internal bool MediaLoading => mediaLoading;
    internal bool FullMediaPlayerVisible => mediaPlayerOverlay.IsVisible;
    internal event Action<string, IReadOnlyList<AudioPlaybackItem>, int>? AudioQueueRequested;
    internal event Action? MediaTogglePlaybackRequested;
    internal event Action? MediaPreviousRequested;
    internal event Action? MediaNextRequested;
    internal event Action? MediaPlaybackRateRequested;
    internal event Action? MediaRepeatRequested;
    internal event Action? MediaCloseRequested;
    internal event Action? MediaRetryRequested;
    internal event Action<int>? MediaQueueIndexRequested;
    internal event Action<TimeSpan>? MediaSeekRequested;
    internal event Action<double>? MediaVolumeRequested;

    internal void SetMediaPlaybackAvailable(bool available)
    {
        mediaPlaybackAvailable = available;
        if (!available) HideMediaBar();
    }

    internal void SetVideoPlaybackHost(IVideoPlaybackHost? host)
    {
        chatPane.VideoPlaybackAvailable = host is not null;
        if (host is null || localVault is not { } vault) return;

        var gate = new SemaphoreSlim(1);
        chatPane.CachedVideoPosterReader = async (chatId, eventId, ct) =>
        {
            await gate.WaitAsync(ct);
            try
            {
                return await Task.Run(() =>
                {
                    if (chatId.Length != 64) return null;
                    byte[]? bytes = vault.OpenCachedVideoAttachment(chatId, eventId, Convert.FromHexString(chatId), ct);
                    if (bytes is null) return null;
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        var frame = host.ReadPoster(bytes);
                        return frame is null ? null : new DecodedAttachmentImage(frame.Width, frame.Height, frame.Pixels);
                    }
                    finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
                }, ct);
            }
            finally { gate.Release(); }
        };
    }

    private void InitializeMediaBar()
    {
        mediaTitle.FontSize = 13.5;
        mediaTitle.FontWeight = FontWeight.SemiBold;
        mediaTitle.Foreground = PrimaryBrush;
        mediaTitle.TextTrimming = TextTrimming.CharacterEllipsis;
        mediaTitle.MaxLines = 1;

        mediaTime.FontSize = 12;
        mediaTime.Foreground = SecondaryBrush;
        mediaTime.VerticalAlignment = VerticalAlignment.Center;
        mediaTime.HorizontalAlignment = HorizontalAlignment.Right;
        mediaTime.MaxLines = 1;
        mediaTime.TextTrimming = TextTrimming.CharacterEllipsis;
        mediaTime.TextAlignment = TextAlignment.Right;
        mediaTime.Margin = new Thickness(8, 0, 2, 0);

        double compactTransport = OperatingSystem.IsAndroid() ? 48 : 32;
        double compactPlay = OperatingSystem.IsAndroid() ? 48 : 36;
        mediaPreviousButton = CreatePlayerButton(Icons.Previous, 17, compactTransport, "Previous track",
            () => MediaPreviousRequested?.Invoke());
        mediaPlayPauseButton = CreatePlayerButton(Icons.Play, 17, compactPlay, "Play audio",
            RequestMediaPlayOrRetry);
        mediaNextButton = CreatePlayerButton(Icons.Next, 17, compactTransport, "Next track",
            () => MediaNextRequested?.Invoke());
        mediaCloseButton = CreatePlayerButton(Icons.Close, 16, compactTransport, "Close audio player",
            () =>
            {
                audioQueueRequestVersion++;
                MediaCloseRequested?.Invoke();
            });
        mediaSpeedButton = CreatePlayerTextButton(mediaRateText, "Playback speed",
            () => MediaPlaybackRateRequested?.Invoke(), 42, compactTransport);
        mediaRepeatButton = CreatePlayerButton(Icons.Repeat, 16, compactTransport, "Repeat off",
            () => MediaRepeatRequested?.Invoke());

        mediaIdentityButton = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center,
            Height = OperatingSystem.IsAndroid() ? 44 : 34,
            MinHeight = OperatingSystem.IsAndroid() ? 44 : 34,
            Padding = new Thickness(6, 0, 4, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0)
        };
        var identityContent = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            VerticalAlignment = VerticalAlignment.Center
        };
        identityContent.Children.Add(mediaTitle);
        Grid.SetColumn(mediaTime, 1);
        identityContent.Children.Add(mediaTime);
        mediaIdentityButton.Content = identityContent;
        mediaIdentityButton.Classes.Add("link");
        AutomationProperties.SetName(mediaIdentityButton, "Open audio player");
        ToolTip.SetTip(mediaIdentityButton, "Open player");
        mediaIdentityButton.Click += (_, _) => OpenMediaPlayer();


        mediaProgress.Minimum = 0;
        mediaProgress.Maximum = 1;
        mediaProgress.Value = 0;
        mediaProgress.Height = 2;
        mediaProgress.MinHeight = 2;
        mediaProgress.VerticalAlignment = VerticalAlignment.Center;
        mediaProgress.Foreground = PrimaryBrush;
        mediaProgress.Background = DividerBrush;
        mediaProgress.IsHitTestVisible = false;
        mediaProgress.IsVisible = false;

        // The track stays measured at the same size. Only its render transforms move.
        mediaTrack.Height = 4;
        mediaTrack.Background = DividerBrush;
        mediaTrack.VerticalAlignment = VerticalAlignment.Center;
        mediaTrack.RenderTransform = mediaTrackScale;
        mediaTrack.IsHitTestVisible = false;
        mediaPlaybackFill.Background = PrimaryBrush;
        mediaPlaybackFill.RenderTransform = mediaPlaybackScale;
        mediaPlaybackFill.RenderTransformOrigin = new RelativePoint(0, 0.5, RelativeUnit.Relative);
        mediaTrack.Children.Add(mediaPlaybackFill);

        // A thin 2 DIP line at rest that thickens into a grab target on hover. Dragging
        // previews the target time and only seeks on release so playback never stutters.
        mediaSeekSurface.Height = 32;
        mediaSeekSurface.Background = Brushes.Transparent;
        mediaSeekSurface.VerticalAlignment = VerticalAlignment.Center;
        mediaSeekSurface.Focusable = true;
        mediaSeekSurface.IsEnabled = false;
        mediaSeekSurface.Cursor = new Cursor(StandardCursorType.Hand);
        ToolTip.SetTip(mediaSeekSurface, "Drag to seek");
        AutomationProperties.SetName(mediaSeekSurface, "Seek audio");
        mediaSeekThumb.Width = 10;
        mediaSeekThumb.Height = 10;
        mediaSeekThumb.CornerRadius = new CornerRadius(5);
        mediaSeekThumb.Background = PrimaryBrush;
        mediaSeekThumb.HorizontalAlignment = HorizontalAlignment.Left;
        mediaSeekThumb.VerticalAlignment = VerticalAlignment.Center;
        mediaSeekThumb.IsVisible = false;
        mediaSeekThumb.IsHitTestVisible = false;
        mediaSeekThumb.RenderTransform = mediaThumbOffset;
        mediaSeekSurface.SizeChanged += (_, _) =>
        {
            if (mediaSeekThumb.IsVisible) PositionMediaSeekThumb(mediaSeekPreviewRatio);
        };
        mediaSeekSurface.PointerEntered += (_, _) => SetMediaSeekHover(true);
        mediaSeekSurface.PointerExited += (_, _) => SetMediaSeekHover(false);
        mediaSeekSurface.PointerPressed += (_, e) =>
        {
            if (!mediaSeekable || mediaSeekPointer is not null) return;
            if (e.Pointer.Type == PointerType.Mouse && !e.GetCurrentPoint(mediaSeekSurface).Properties.IsLeftButtonPressed) return;
            mediaSeekPointer = e.Pointer;
            e.Pointer.Capture(mediaSeekSurface);
            UpdateMediaSeekDrag(e.GetPosition(mediaSeekSurface).X);
            e.Handled = true;
        };
        mediaSeekSurface.PointerMoved += (_, e) =>
        {
            if (e.Pointer != mediaSeekPointer) return;
            UpdateMediaSeekDrag(e.GetPosition(mediaSeekSurface).X);
            e.Handled = true;
        };
        mediaSeekSurface.PointerReleased += (_, e) =>
        {
            if (e.Pointer != mediaSeekPointer) return;
            UpdateMediaSeekDrag(e.GetPosition(mediaSeekSurface).X);
            double target = mediaSeekPreviewRatio * mediaTotalSeconds;
            mediaSeekPointer = null;
            e.Pointer.Capture(null);
            SetMediaSeekHover(mediaSeekHovered);
            MediaSeekRequested?.Invoke(TimeSpan.FromSeconds(target));
            e.Handled = true;
        };
        mediaSeekSurface.PointerCaptureLost += (_, e) =>
        {
            if (e.Pointer != mediaSeekPointer) return;
            mediaSeekPointer = null;
            ShowDockedPosition(mediaPositionShown, TimeSpan.FromSeconds(mediaTotalSeconds));
            SetMediaSeekHover(mediaSeekHovered);
        };
        mediaSeekSurface.KeyDown += (_, e) =>
        {
            if (!mediaSeekable || mediaSeekPointer is not null ||
                e.Key is not (Key.Left or Key.Right or Key.Home or Key.End)) return;
            double target = e.Key switch
            {
                Key.Left => mediaPositionShown.TotalSeconds - 5,
                Key.Right => mediaPositionShown.TotalSeconds + 5,
                Key.Home => 0,
                _ => mediaTotalSeconds
            };
            MediaSeekRequested?.Invoke(TimeSpan.FromSeconds(Math.Clamp(target, 0, mediaTotalSeconds)));
            e.Handled = true;
        };

        var dockedVolumeIcon = Icons.Stroke(Icons.Volume, 16, SecondaryBrush);
        ConfigureVolumeSlider(mediaVolumeSlider, "Audio volume", 62);
        mediaVolumeHost = new Border
        {
            Padding = new Thickness(2, 0),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { dockedVolumeIcon, mediaVolumeSlider }
            }
        };

        AutomationProperties.SetName(mediaBarArtwork, "Now playing artwork");
        mediaBarTransportIcon.HorizontalAlignment = HorizontalAlignment.Center;
        mediaBarTransportIcon.VerticalAlignment = VerticalAlignment.Center;
        mediaBarTransportIcon.Content = Icons.Stroke(Icons.Play, 15, Palette.VoicePlayInk, 2);
        var transportChip = new Border
        {
            Width = 26, Height = 26, CornerRadius = new CornerRadius(13),
            Background = Palette.VoicePlaySurface, BorderBrush = Palette.VoicePlayBorder,
            BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Child = mediaBarTransportIcon
        };
        mediaPlayPauseButton.Content = new Border
        {
            Width = compactPlay - 4, Height = compactPlay - 4, CornerRadius = new CornerRadius((compactPlay - 4) / 2),
            ClipToBounds = true,
            Background = RaisedBrush,
            Child = new Grid { Children = { mediaBarArtwork, transportChip } }
        };
        var controls = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*,Auto,Auto,Auto,Auto"),
            ColumnSpacing = 2,
            Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                mediaPreviousButton, mediaPlayPauseButton, mediaNextButton,
                mediaIdentityButton, mediaSpeedButton, mediaRepeatButton,
                mediaVolumeHost, mediaCloseButton
            }
        };
        Grid.SetColumn(mediaPlayPauseButton, 1);
        Grid.SetColumn(mediaNextButton, 2);
        Grid.SetColumn(mediaIdentityButton, 3);
        Grid.SetColumn(mediaSpeedButton, 4);
        Grid.SetColumn(mediaRepeatButton, 5);
        Grid.SetColumn(mediaVolumeHost, 6);
        Grid.SetColumn(mediaCloseButton, 7);

        var seekRow = new Grid { Children = { mediaTrack, mediaProgress, mediaSeekSurface, mediaSeekThumb } };
        var docked = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto") };
        docked.Children.Add(controls);
        Grid.SetRow(seekRow, 1);
        docked.Children.Add(seekRow);
        mediaBar.Child = docked;
        mediaBar.Background = ChromeBrush;
        mediaBar.BorderBrush = DividerBrush;
        mediaBar.BorderThickness = new Thickness(0, 0, 0, 1);
        mediaBar.Padding = new Thickness(10, 5, 8, 0);
        mediaBar.IsVisible = false;
        mediaBar.SizeChanged += (_, e) => UpdateMediaBarDensity(e.NewSize.Width);
        AutomationProperties.SetName(mediaBar, "Audio player");
        chatMediaBarHost.Children.Add(mediaBar);
        mediaBarHost = chatMediaBarHost;
        chatPane.MediaBarHost.Content = chatMediaBarHost;
        BindMediaBarOpenGesture();

        InitializeFullMediaPlayer();
    }

    private void InitializeFullMediaPlayer()
    {
        bool android = OperatingSystem.IsAndroid();
        fullMediaTitle.FontSize = android ? 24 : 21;
        fullMediaTitle.FontWeight = FontWeight.SemiBold;
        fullMediaTitle.Foreground = PrimaryBrush;
        fullMediaTitle.TextAlignment = TextAlignment.Center;
        fullMediaTitle.TextWrapping = TextWrapping.Wrap;
        fullMediaTitle.MaxLines = 2;
        fullMediaDetail.FontSize = android ? 13.5 : 12.5;
        fullMediaDetail.Foreground = SecondaryBrush;
        fullMediaDetail.TextAlignment = TextAlignment.Center;
        fullMediaDetail.TextTrimming = TextTrimming.CharacterEllipsis;
        fullMediaDetail.MinHeight = 20;
        fullMediaDetail.MaxLines = 1;
        fullMediaElapsed.FontSize = android ? 13 : 12;
        fullMediaElapsed.Foreground = SecondaryBrush;
        fullMediaDuration.FontSize = android ? 13 : 12;
        fullMediaDuration.Foreground = SecondaryBrush;
        fullMediaDuration.HorizontalAlignment = HorizontalAlignment.Right;

        double coverSize = android ? 240 : 224;
        fullMediaCoverFallback = new ContentControl
        {
            Content = Icons.Stroke(Icons.Music, android ? 58 : 50, SecondaryBrush, 1.8),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = true
        };
        fullMediaCover = new Border
        {
            Width = coverSize, Height = coverSize,
            CornerRadius = new CornerRadius(android ? 28 : 22),
            Background = RaisedBrush,
            BorderBrush = StrokeBrush,
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new Grid { Children = { fullMediaArtwork, fullMediaCoverFallback } }
        };
        AutomationProperties.SetName(fullMediaCover, "Album artwork");

        double fullControl = android ? 56 : 50;
        double playControl = android ? 84 : 72;
        double toolControl = android ? 48 : 44;
        fullMediaCloseButton = CreatePlayerButton(Icons.ChevronDown, 22, android ? 48 : 40, "Close full player",
            () => CloseMediaPlayer());
        fullMediaPreviousButton = CreatePlayerButton(Icons.Previous, 25, fullControl, "Full player previous track",
            () => MediaPreviousRequested?.Invoke());
        if (!android) ToolTip.SetTip(fullMediaPreviousButton, "Previous track");
        fullMediaNextButton = CreatePlayerButton(Icons.Next, 25, fullControl, "Full player next track",
            () => MediaNextRequested?.Invoke());
        if (!android) ToolTip.SetTip(fullMediaNextButton, "Next track");
        fullMediaPlayPauseButton = new Button
        {
            Width = playControl,
            Height = playControl,
            MinWidth = playControl,
            MinHeight = playControl,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(playControl / 2),
            Background = PrimaryBrush,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        fullMediaPlayPauseButton.Classes.Add("icon-btn");
        fullMediaPlayPauseButton.Content = Icons.Stroke(Icons.Play, android ? 32 : 27, CanvasBrush);
        AutomationProperties.SetName(fullMediaPlayPauseButton, "Full player play audio");
        ToolTip.SetTip(fullMediaPlayPauseButton, "Play");
        fullMediaPlayPauseButton.Click += (_, _) => RequestMediaPlayOrRetry();
        fullMediaSpeedButton = CreatePlayerTextButton(fullMediaRateText, "Full player playback speed",
            () => MediaPlaybackRateRequested?.Invoke(), android ? 60 : 54, toolControl);
        if (!android) ToolTip.SetTip(fullMediaSpeedButton, "Playback speed");
        fullMediaRateText.FontSize = android ? 13.5 : 12.5;
        fullMediaRepeatButton = CreatePlayerButton(Icons.Repeat, android ? 22 : 19, toolControl, "Full player repeat off",
            () => MediaRepeatRequested?.Invoke());
        if (!android) ToolTip.SetTip(fullMediaRepeatButton, "Repeat off");
        fullMediaQueueButton = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children =
                {
                    Icons.Stroke(Icons.ListMusic, android ? 19 : 16, SecondaryBrush),
                    new TextBlock { Text = "Queue", FontSize = android ? 13.5 : 12, FontWeight = FontWeight.SemiBold, Foreground = SecondaryBrush }
                }
            },
            Width = android ? 96 : 88,
            MinWidth = android ? 96 : 88,
            Height = toolControl,
            Padding = new Thickness(12, 0),
            CornerRadius = new CornerRadius(12),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            IsVisible = false
        };
        fullMediaQueueButton.Classes.Add("icon-btn");
        AutomationProperties.SetName(fullMediaQueueButton, "Open audio queue");
        ToolTip.SetTip(fullMediaQueueButton, "Audio in this chat");
        fullMediaQueueButton.Click += (_, _) => OpenMediaQueue();

        ConfigureMediaSeek(fullMediaSeek, "Seek audio in full player", android ? 40 : 24);
        var seekPanel = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new Grid { MinHeight = android ? 30 : 24, Children = { fullMediaSeek, fullMediaLoadingBar } },
                new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,*"),
                    Children = { fullMediaElapsed, fullMediaDuration }
                }
            }
        };
        Grid.SetColumn(fullMediaDuration, 1);
        fullMediaLoadingBar.Minimum = 0;
        fullMediaLoadingBar.Maximum = 1;
        fullMediaLoadingBar.Value = 0;
        fullMediaLoadingBar.Height = 3;
        fullMediaLoadingBar.MinHeight = 3;
        fullMediaLoadingBar.HorizontalAlignment = HorizontalAlignment.Stretch;
        fullMediaLoadingBar.VerticalAlignment = VerticalAlignment.Center;
        fullMediaLoadingBar.Foreground = PrimaryBrush;
        fullMediaLoadingBar.Background = DividerBrush;
        fullMediaLoadingBar.IsHitTestVisible = false;
        fullMediaLoadingBar.IsVisible = false;

        var transport = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = android ? 30 : 24,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { fullMediaPreviousButton, fullMediaPlayPauseButton, fullMediaNextButton }
        };

        ConfigureVolumeSlider(fullMediaVolumeSlider, "Full player audio volume", 112);
        fullMediaVolumeHost = new Border
        {
            IsVisible = !OperatingSystem.IsAndroid(),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { Icons.Stroke(Icons.Volume, 17, SecondaryBrush), fullMediaVolumeSlider }
            }
        };
        var tools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = android ? 12 : 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { fullMediaSpeedButton, fullMediaRepeatButton, fullMediaQueueButton, fullMediaVolumeHost }
        };

        var body = new StackPanel
        {
            Spacing = android ? 20 : 16,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MaxWidth = android ? 520 : 480,
            Margin = new Thickness(24, android ? 14 : 10, 24, 28),
            Children = { fullMediaCover, fullMediaTitle, fullMediaDetail, seekPanel, transport, tools }
        };
        fullMediaBodyScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = body
        };
        fullMediaTopBackButton = CreatePlayerButton(Icons.ChevronLeft, 20, 40, "Back to player",
            () => CloseMediaQueue());
        fullMediaTopBackButton.IsVisible = false;
        var queueTitle = new TextBlock
        {
            Text = "Audio in this chat",
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = PrimaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        var queueHeader = new Grid
        {
            Margin = new Thickness(16, 6, 16, 10),
            Children = { queueTitle }
        };
        mediaQueueList.ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel());
        mediaQueueList.ItemTemplate = new FuncDataTemplate<MediaQueueRow>((row, _) => CreateMediaQueueRow(row), supportsRecycling: false);
        var queueScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = mediaQueueList,
            Padding = new Thickness(12, 0, 12, 16)
        };
        var queueLayout = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        queueLayout.Children.Add(queueHeader);
        Grid.SetRow(queueScroll, 1);
        queueLayout.Children.Add(queueScroll);
        fullMediaQueuePanel.Child = queueLayout;
        var bodyHost = new Grid();
        bodyHost.Children.Add(fullMediaBodyScroll);
        bodyHost.Children.Add(fullMediaQueuePanel);
        var topBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Margin = new Thickness(12, android ? 6 : 10, 12, 0),
            MinHeight = android ? 48 : 40,
            Children = { fullMediaCloseButton, fullMediaTopBackButton }
        };
        if (android)
        {
            var grabber = new Border
            {
                Width = 40, Height = 4, CornerRadius = new CornerRadius(2),
                Background = SecondaryBrush, Opacity = 0.45, IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(grabber, 1);
            topBar.Children.Add(grabber);
        }
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        layout.Children.Add(topBar);
        Grid.SetRow(bodyHost, 1);
        layout.Children.Add(bodyHost);

        mediaPlayerCard.Background = android ? CanvasBrush : InsetBrush;
        mediaPlayerCard.BorderBrush = StrokeBrush;
        mediaPlayerCard.BorderThickness = android ? new Thickness(0) : new Thickness(1);
        mediaPlayerCard.CornerRadius = android ? new CornerRadius(0) : new CornerRadius(18);
        mediaPlayerCard.MaxWidth = android ? double.PositiveInfinity : 520;
        mediaPlayerCard.Margin = android ? new Thickness(0) : new Thickness(24);
        mediaPlayerCard.HorizontalAlignment = HorizontalAlignment.Stretch;
        mediaPlayerCard.VerticalAlignment = android ? VerticalAlignment.Stretch : VerticalAlignment.Center;
        mediaPlayerCard.Child = layout;
        KeyboardNavigation.SetTabNavigation(mediaPlayerCard, KeyboardNavigationMode.Cycle);
        mediaPlayerCard.SizeChanged += (_, _) => UpdateFullMediaCoverSize();
        mediaPlayerOverlay.SizeChanged += (_, _) => UpdateFullMediaCoverSize();
        mediaPlayerCard.PointerPressed += (_, e) => e.Handled = true;

        mediaPlayerOverlay.Background = Palette.Scrim;
        mediaPlayerOverlay.Child = mediaPlayerCard;
        mediaPlayerOverlay.IsVisible = false;
        mediaPlayerOverlay.PointerPressed += (_, e) =>
        {
            if (ReferenceEquals(e.Source, mediaPlayerOverlay)) CloseMediaPlayer();
        };
        AutomationProperties.SetName(mediaPlayerOverlay, "Full audio player");
        if (OperatingSystem.IsAndroid()) BindMediaFullScreenGesture();
    }

    private void UpdateFullMediaCoverSize()
    {
        double availableWidth = mediaPlayerOverlay.Bounds.Width;
        double availableHeight = mediaPlayerOverlay.Bounds.Height;
        if (availableWidth <= 0 || availableHeight <= 0) return;
        bool android = OperatingSystem.IsAndroid();
        double cardWidth = android ? availableWidth : Math.Min(520, Math.Max(280, availableWidth - 48));
        double cardHeight = android ? availableHeight : Math.Max(360, availableHeight - 48);
        double cover = Math.Clamp(Math.Min(cardWidth - 64, cardHeight * (android ? 0.36 : 0.38)), 150, android ? 320 : 280);
        if (Math.Abs(fullMediaCover.Width - cover) < 0.5) return;
        fullMediaCover.Width = cover;
        fullMediaCover.Height = cover;
    }

    private Button CreatePlayerButton(string icon, double iconSize, double size, string name, Action action)
    {
        var button = new Button
        {
            Width = size,
            Height = size,
            MinWidth = size,
            MinHeight = size,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = Icons.Stroke(icon, iconSize, SecondaryBrush)
        };
        button.Classes.Add("icon-btn");
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
        button.Click += (_, _) => action();
        return button;
    }

    private static Button CreatePlayerTextButton(TextBlock label, string name, Action action, double width = 42, double height = 32)
    {
        label.FontSize = 12;
        label.FontWeight = FontWeight.SemiBold;
        label.Foreground = SecondaryBrush;
        label.HorizontalAlignment = HorizontalAlignment.Center;
        label.VerticalAlignment = VerticalAlignment.Center;
        var button = new Button
        {
            Content = label,
            Width = width,
            Height = height,
            MinWidth = width,
            MinHeight = height,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        button.Classes.Add("icon-btn");
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, "Playback speed");
        button.Click += (_, _) => action();
        return button;
    }

    private void ConfigureMediaSeek(Slider slider, string name, double height)
    {
        slider.Minimum = 0;
        slider.Maximum = 1;
        slider.Value = 0;
        slider.IsEnabled = false;
        slider.MinHeight = height;
        slider.HorizontalAlignment = HorizontalAlignment.Stretch;
        slider.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(slider, name);
        slider.ValueChanged += (_, e) =>
        {
            if (updatingMediaSeek || !slider.IsEnabled) return;
            SetMediaText(fullMediaElapsed, FormatMediaTime(TimeSpan.FromSeconds(e.NewValue)));
        };
        // Slider class handlers can mark touch press/release handled before instance
        // bubble handlers see them. Listen in the tunnel as well, or Android drags
        // never commit their new position.
        slider.AddHandler(InputElement.PointerPressedEvent, (_, _) => mediaSeekInteracting = true,
            RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        slider.AddHandler(InputElement.PointerReleasedEvent, (_, _) =>
        {
            if (!mediaSeekInteracting) return;
            mediaSeekInteracting = false;
            CommitMediaSeek(slider);
        }, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        slider.PointerCaptureLost += (_, _) =>
        {
            if (!mediaSeekInteracting) return;
            mediaSeekInteracting = false;
            // A lost touch cancels the drag instead of seeking to where it stopped.
            updatingMediaSeek = true;
            fullMediaSeek.Value = Math.Clamp(mediaPositionShown.TotalSeconds, 0, Math.Max(1, mediaTotalSeconds));
            updatingMediaSeek = false;
            SetMediaText(fullMediaElapsed, FormatMediaTime(mediaPositionShown));
        };
        slider.KeyUp += (_, _) => CommitMediaSeek(slider);
    }

    private void ConfigureVolumeSlider(Slider slider, string name, double width)
    {
        slider.Minimum = 0;
        slider.Maximum = 1;
        slider.Value = mediaVolume;
        slider.Width = width;
        slider.MinHeight = 24;
        slider.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(slider, name);
        slider.ValueChanged += (_, e) =>
        {
            if (updatingMediaVolume) return;
            mediaVolume = Math.Clamp(e.NewValue, 0, 1);
            MediaVolumeRequested?.Invoke(mediaVolume);
        };
    }

    private void UpdateMediaBarDensity(double width)
    {
        bool android = OperatingSystem.IsAndroid();
        bool showVolume = !android && width >= 640;
        bool showTime = width >= 290 || mediaLoading || mediaFailed;
        bool voice = mediaQueueItems.Count > 0 && mediaQueueItems[mediaQueueIndex].IsVoice;
        bool hasNavigation = !voice && mediaQueueItems.Count > 1;
        mediaPreviousButton.IsVisible = mediaNextButton.IsVisible = hasNavigation;
        fullMediaPreviousButton.IsVisible = fullMediaNextButton.IsVisible = hasNavigation;
        fullMediaRepeatButton.IsVisible = !voice;
        bool showRepeat = !voice && width >= (android ? 400 : 330);
        bool showSpeed = !voice && width >= (android ? 430 : 350);
        if (mediaVolumeHost.IsVisible != showVolume) mediaVolumeHost.IsVisible = showVolume;
        if (mediaTime.IsVisible != showTime) mediaTime.IsVisible = showTime;
        if (mediaRepeatButton.IsVisible != showRepeat) mediaRepeatButton.IsVisible = showRepeat;
        if (mediaSpeedButton.IsVisible != showSpeed) mediaSpeedButton.IsVisible = showSpeed;
    }

    internal void ShowMediaBar(string title, TimeSpan duration, bool hasPrevious = false, bool hasNext = false,
        double playbackRate = 1, MediaRepeatMode repeat = MediaRepeatMode.Off, double volume = 1, string? detail = null,
        WriteableBitmap? artwork = null)
    {
        if (!mediaPlaybackAvailable)
        {
            if (artwork is not null) AttachmentBitmap.ClearAndDispose(artwork);
            return;
        }
        SetMediaArtwork(artwork);
        mediaLoading = false;
        mediaFailed = false;
        fullMediaLoadingBar.IsVisible = false;
        fullMediaSeek.IsVisible = true;
        mediaTrack.IsVisible = true;
        mediaProgress.IsVisible = false;
        mediaProgress.IsIndeterminate = false;
        mediaPlayPauseButton.IsEnabled = true;
        fullMediaPlayPauseButton.IsEnabled = true;
        SetMediaText(mediaTitle, title);
        SetMediaText(fullMediaTitle, title);
        SetMediaText(fullMediaDetail, detail ?? "");
        fullMediaDetail.IsVisible = true;
        mediaHasPrevious = hasPrevious;
        mediaHasNext = hasNext;
        mediaRepeat = repeat;
        mediaRate = Math.Clamp(playbackRate, 0.5, 2);
        mediaVolume = Math.Clamp(volume, 0, 1);
        ApplyMediaQueueState();
        ApplyMediaPlaybackRate();
        ApplyMediaRepeatState();
        SetMediaVolume(mediaVolume);
        mediaBar.IsVisible = true;
        UpdateMediaBarDensity(mediaBar.Bounds.Width);
        UpdateMediaBar(TimeSpan.Zero, duration, playing: true);
    }

    internal void ShowMediaLoading(string title, bool hasPrevious, bool hasNext, double playbackRate,
        MediaRepeatMode repeat, double volume, string? detail = null)
    {
        if (!mediaPlaybackAvailable) return;
        SetMediaArtwork(null);
        mediaLoading = true;
        mediaFailed = false;
        mediaWasPlaying = false;
        SetMediaText(mediaTitle, title);
        SetMediaText(fullMediaTitle, title);
        SetMediaText(fullMediaDetail, detail ?? "Preparing audio…");
        fullMediaDetail.IsVisible = true;
        mediaHasPrevious = hasPrevious;
        mediaHasNext = hasNext;
        mediaRepeat = repeat;
        mediaRate = Math.Clamp(playbackRate, 0.5, 2);
        mediaVolume = Math.Clamp(volume, 0, 1);
        ApplyMediaQueueState();
        ApplyMediaPlaybackRate();
        ApplyMediaRepeatState();
        SetMediaVolume(mediaVolume);
        mediaPlayPauseButton.IsEnabled = false;
        fullMediaPlayPauseButton.IsEnabled = false;
        SetMediaTransport(playing: false);
        ResetMediaSeek();
        fullMediaSeek.IsVisible = false;
        mediaTrack.IsVisible = false;
        mediaProgress.IsVisible = true;
        SetMediaText(mediaTime, "Preparing…");
        SetMediaText(fullMediaElapsed, "");
        SetMediaText(fullMediaDuration, "");
        ShowUnknownMediaProgress();
        fullMediaLoadingBar.IsVisible = true;
        mediaBar.IsVisible = true;
        UpdateMediaBarDensity(mediaBar.Bounds.Width);
    }

    internal void UpdateMediaLoadingProgress(int completedBytes, int totalBytes)
    {
        if (!mediaLoading || totalBytes <= 0) return;
        int completed = Math.Clamp(completedBytes, 0, totalBytes);
        if (mediaProgress.IsIndeterminate) mediaProgress.IsIndeterminate = false;
        if (mediaProgress.Maximum != totalBytes) mediaProgress.Maximum = totalBytes;
        if (mediaProgress.Value != completed) mediaProgress.Value = completed;
        if (fullMediaLoadingBar.IsIndeterminate) fullMediaLoadingBar.IsIndeterminate = false;
        if (fullMediaLoadingBar.Maximum != totalBytes) fullMediaLoadingBar.Maximum = totalBytes;
        if (fullMediaLoadingBar.Value != completed) fullMediaLoadingBar.Value = completed;
        SetMediaText(mediaTime, "Downloading…");
        SetMediaText(fullMediaDetail, $"Downloading {AttachmentPresentation.Size(completed)} of {AttachmentPresentation.Size(totalBytes)}");
    }

    internal void MarkMediaOpening()
    {
        if (!mediaLoading) return;
        ShowUnknownMediaProgress();
        SetMediaText(mediaTime, "Opening…");
        SetMediaText(fullMediaDetail, "Opening audio…");
    }

    private void ShowUnknownMediaProgress()
    {
        if (mediaProgress.Value != 0) mediaProgress.Value = 0;
        if (mediaProgress.Maximum != 1) mediaProgress.Maximum = 1;
        if (fullMediaLoadingBar.Value != 0) fullMediaLoadingBar.Value = 0;
        if (fullMediaLoadingBar.Maximum != 1) fullMediaLoadingBar.Maximum = 1;
        bool animate = !MotionReduced;
        if (mediaProgress.IsIndeterminate != animate) mediaProgress.IsIndeterminate = animate;
        if (fullMediaLoadingBar.IsIndeterminate != animate) fullMediaLoadingBar.IsIndeterminate = animate;
    }

    internal void ShowMediaError(string title, string message)
    {
        if (!mediaPlaybackAvailable) return;
        SetMediaArtwork(null);
        mediaLoading = false;
        mediaFailed = true;
        mediaWasPlaying = false;
        SetMediaText(mediaTitle, title);
        SetMediaText(fullMediaTitle, title);
        SetMediaText(fullMediaDetail, message);
        fullMediaDetail.IsVisible = true;
        ApplyMediaQueueState();
        mediaPlayPauseButton.IsEnabled = true;
        fullMediaPlayPauseButton.IsEnabled = true;
        SetMediaTransport(playing: false, failed: true);
        ResetMediaSeek();
        fullMediaSeek.IsVisible = true;
        mediaTrack.IsVisible = true;
        mediaProgress.IsVisible = false;
        SetMediaText(mediaTime, "Failed");
        SetMediaText(fullMediaElapsed, "");
        SetMediaText(fullMediaDuration, "");
        mediaProgress.IsIndeterminate = false;
        fullMediaLoadingBar.IsVisible = false;
        mediaProgress.Minimum = 0;
        mediaProgress.Maximum = 1;
        mediaProgress.Value = 0;
        mediaBar.IsVisible = true;
        UpdateMediaBarDensity(mediaBar.Bounds.Width);
    }

    internal void UpdateVoiceMetadata(string eventId, byte[] peaks, TimeSpan duration) =>
        chatPane.UpdateVoiceMetadata(eventId, peaks, duration);

    internal void UpdateMediaBar(TimeSpan position, TimeSpan duration, bool playing)
    {
        if (!mediaBar.IsVisible || mediaLoading || mediaFailed) return;
        double total = Math.Max(0, duration.TotalSeconds);
        double current = total > 0 ? Math.Clamp(position.TotalSeconds, 0, total) : Math.Max(0, position.TotalSeconds);
        bool animate = playing && mediaWasPlaying && !MotionReduced && total == mediaTotalSeconds &&
            current >= mediaPositionShown.TotalSeconds && current - mediaPositionShown.TotalSeconds <= 1.25;
        mediaWasPlaying = playing;
        mediaTotalSeconds = total;
        mediaPositionShown = TimeSpan.FromSeconds(current);
        bool seekable = total > 0;
        if (mediaSeekable != seekable)
        {
            mediaSeekable = seekable;
            mediaSeekSurface.IsEnabled = seekable;
            fullMediaSeek.IsEnabled = seekable;
        }
        if (mediaSeekPointer is null) ShowDockedPosition(mediaPositionShown, TimeSpan.FromSeconds(total), animate);
        if (!mediaSeekInteracting)
        {
            if (mediaPlayerOverlay.IsVisible) UpdateFullMediaSeek();
            SetMediaText(fullMediaElapsed, FormatMediaTime(mediaPositionShown));
        }
        SetMediaText(fullMediaDuration, FormatMediaTime(TimeSpan.FromSeconds(total)));
        SetMediaTransport(playing);
        UpdateChatAudioPlayback(CurrentMediaEventId, mediaPositionShown, TimeSpan.FromSeconds(total), playing);
    }

    private void SetMediaTransport(bool playing, bool failed = false)
    {
        string name = failed ? "Retry audio" : playing ? "Pause audio" : "Play audio";
        if (AutomationProperties.GetName(mediaPlayPauseButton) == name) return;

        string icon = failed ? Icons.Refresh : playing ? Icons.Pause : Icons.Play;
        string action = failed ? "Retry" : playing ? "Pause" : "Play";
        mediaBarTransportIcon.Content = Icons.Stroke(icon, 15, Palette.VoicePlayInk, 2);
        fullMediaPlayPauseButton.Content = Icons.Stroke(icon, OperatingSystem.IsAndroid() ? 32 : 27, CanvasBrush);
        AutomationProperties.SetName(mediaPlayPauseButton, name);
        AutomationProperties.SetName(fullMediaPlayPauseButton, "Full player " + name.ToLowerInvariant());
        ToolTip.SetTip(mediaPlayPauseButton, action);
        ToolTip.SetTip(fullMediaPlayPauseButton, action);
    }

    private void UpdateFullMediaSeek()
    {
        updatingMediaSeek = true;
        double maximum = Math.Max(1, mediaTotalSeconds);
        if (fullMediaSeek.Maximum != maximum) fullMediaSeek.Maximum = maximum;
        double value = Math.Clamp(mediaPositionShown.TotalSeconds, 0, maximum);
        if (!mediaSeekInteracting && fullMediaSeek.Value != value) fullMediaSeek.Value = value;
        updatingMediaSeek = false;
    }

    private void UpdateChatAudioPlayback(string? eventId, TimeSpan position, TimeSpan duration, bool playing)
    {
        // Voice waveforms need sub-second updates even when the time label hasn't changed.
        if (mediaChatEventId == eventId && eventId is not null && mediaQueueItems.Count > 0 &&
            mediaQueueItems[mediaQueueIndex].IsVoice && mediaChatPlaying == playing &&
            mediaChatDurationSecond == duration.Ticks / TimeSpan.TicksPerSecond)
        {
            chatPane.UpdateVoicePlayback(eventId, position, duration, playing);
            return;
        }
        long positionSecond = position.Ticks / TimeSpan.TicksPerSecond;
        long durationSecond = duration.Ticks / TimeSpan.TicksPerSecond;
        if (mediaChatEventId == eventId && mediaChatPositionSecond == positionSecond &&
            mediaChatDurationSecond == durationSecond && mediaChatPlaying == playing) return;

        mediaChatEventId = eventId;
        mediaChatPositionSecond = positionSecond;
        mediaChatDurationSecond = durationSecond;
        mediaChatPlaying = playing;
        chatPane.UpdateAudioPlayback(eventId, position, duration, playing);
    }

    private static void SetMediaText(TextBlock label, string text)
    {
        if (!string.Equals(label.Text, text, StringComparison.Ordinal)) label.Text = text;
    }

    private string? CurrentMediaEventId => mediaQueueItems.Count > 0 && mediaQueueIndex >= 0 &&
        mediaQueueIndex < mediaQueueItems.Count ? mediaQueueItems[mediaQueueIndex].EventId : null;

    internal void SetMediaPlaybackRate(double rate)
    {
        mediaRate = Math.Clamp(rate, 0.5, 2);
        ApplyMediaPlaybackRate();
    }

    internal void SetMediaRepeat(MediaRepeatMode repeat)
    {
        mediaRepeat = repeat;
        ApplyMediaRepeatState();
    }

    internal void SetMediaVolume(double volume)
    {
        mediaVolume = Math.Clamp(volume, 0, 1);
        updatingMediaVolume = true;
        mediaVolumeSlider.Value = mediaVolume;
        fullMediaVolumeSlider.Value = mediaVolume;
        updatingMediaVolume = false;
    }

    private void ApplyMediaQueueState()
    {
        mediaPreviousButton.IsEnabled = mediaHasPrevious;
        fullMediaPreviousButton.IsEnabled = mediaHasPrevious;
        mediaNextButton.IsEnabled = mediaHasNext;
        fullMediaNextButton.IsEnabled = mediaHasNext;
    }

    private void ApplyMediaPlaybackRate()
    {
        string label = mediaRate >= 1.999 ? "2×" : mediaRate >= 1.499 ? "1.5×" : mediaRate >= 1.249 ? "1.25×" : "1×";
        mediaRateText.Text = label;
        fullMediaRateText.Text = label;
        AutomationProperties.SetName(mediaSpeedButton, $"Playback speed {label}");
        AutomationProperties.SetName(fullMediaSpeedButton, $"Full player playback speed {label}");
        ToolTip.SetTip(mediaSpeedButton, $"Playback speed: {label}");
        ToolTip.SetTip(fullMediaSpeedButton, $"Playback speed: {label}");
    }

    private void ApplyMediaRepeatState()
    {
        bool active = mediaRepeat != MediaRepeatMode.Off;
        IBrush repeatBrush = active ? PrimaryBrush : SecondaryBrush;
        string icon = mediaRepeat == MediaRepeatMode.One ? Icons.RepeatOne : Icons.Repeat;
        mediaRepeatButton.Content = Icons.Stroke(icon, 16, repeatBrush);
        fullMediaRepeatButton.Content = Icons.Stroke(icon, 19, repeatBrush);
        mediaRepeatButton.Background = active ? Palette.Selected : Brushes.Transparent;
        fullMediaRepeatButton.Background = active ? Palette.Selected : Brushes.Transparent;
        string state = mediaRepeat switch
        {
            MediaRepeatMode.All => "repeat all",
            MediaRepeatMode.One => "repeat one",
            _ => "repeat off"
        };
        string repeatLabel = char.ToUpperInvariant(state[0]) + state[1..];
        AutomationProperties.SetName(mediaRepeatButton, repeatLabel);
        AutomationProperties.SetName(fullMediaRepeatButton, "Full player " + state);
        ToolTip.SetTip(mediaRepeatButton, repeatLabel);
        ToolTip.SetTip(fullMediaRepeatButton, repeatLabel);
    }

    internal void UpdateMediaQueue(IReadOnlyList<AudioPlaybackItem> items, int currentIndex, string? chatId = null)
    {
        mediaQueueItems = items.ToArray();
        mediaQueueChatId = chatId ?? mediaQueueChatId;
        mediaQueueIndex = mediaQueueItems.Count == 0 ? 0 : Math.Clamp(currentIndex, 0, mediaQueueItems.Count - 1);
        UpdateChatAudioPlayback(CurrentMediaEventId, TimeSpan.Zero, TimeSpan.Zero, playing: false);
        UpdateMediaBarDensity(mediaBar.Bounds.Width);
        fullMediaQueueButton.IsVisible = mediaQueueItems.Count > 1;
        var rows = new List<MediaQueueRow>(mediaQueueItems.Count);
        for (int i = 0; i < mediaQueueItems.Count; i++)
            rows.Add(new MediaQueueRow(i, mediaQueueItems[i], i == mediaQueueIndex));
        mediaQueueList.ItemsSource = rows;
    }

    private Control? CreateMediaQueueRow(MediaQueueRow? entry)
    {
        if (entry is null) return null;
        var item = entry.Item;
        bool active = entry.Active;
        int target = entry.Index;
        var artwork = new Image { Stretch = Stretch.UniformToFill, IsVisible = false };
        var stateIcon = new ContentControl
        {
            Content = Icons.Stroke(active ? Icons.Pause : Icons.Play, 14, Palette.VoicePlayInk, 2),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var badge = new Border
        {
            Width = 38,
            Height = 38,
            CornerRadius = new CornerRadius(19),
            Background = Palette.VoicePlaySurface,
            BorderBrush = Palette.VoicePlayBorder,
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Grid
            {
                Children =
                {
                    artwork,
                    new Border
                    {
                        Width = 38,
                        Height = 38,
                        CornerRadius = new CornerRadius(19),
                        Background = new SolidColorBrush(Color.FromArgb(64, 0, 0, 0)),
                        Child = new Border
                        {
                            Width = 26, Height = 26, CornerRadius = new CornerRadius(13),
                            Background = Palette.VoicePlaySurface, BorderBrush = Palette.VoicePlayBorder,
                            BorderThickness = new Thickness(1), Child = stateIcon
                        }
                    }
                }
            }
        };
        var labels = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(new TextBlock
        {
            Text = item.Title, FontSize = 13.5, FontWeight = FontWeight.SemiBold,
            Foreground = PrimaryBrush, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1
        });
        var subtitle = new TextBlock
        {
            Text = active ? "Current track" : AttachmentPresentation.Size(item.ByteCount),
            FontSize = 11.5, Foreground = SecondaryBrush
        };
        labels.Children.Add(subtitle);
        var indexText = new TextBlock
        {
            Text = $"{entry.Index + 1}", FontSize = 11.5, Foreground = MutedBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 10,
            Children = { badge, labels, indexText }
        };
        Grid.SetColumn(labels, 1);
        Grid.SetColumn(indexText, 2);
        var button = new Button
        {
            Content = grid, Padding = new Thickness(10, 8), MinHeight = 52, CornerRadius = new CornerRadius(10),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = active ? Palette.Selected : Brushes.Transparent, Foreground = PrimaryBrush,
            BorderBrush = active ? Palette.Stroke : Brushes.Transparent, BorderThickness = new Thickness(1)
        };
        button.Classes.Add("link");
        AutomationProperties.SetName(button, active ? $"Current track {item.Title}" : $"Play {item.Title} from queue");
        button.Click += (_, _) =>
        {
            CloseMediaQueue();
            MediaQueueIndexRequested?.Invoke(target);
        };

        CancellationTokenSource? cancellation = null;
        CachedAudioPreview? preview = null;
        string idleMeta = active ? "Current track" : AttachmentPresentation.Size(item.ByteCount);
        void ResetVisuals()
        {
            artwork.Source = null;
            artwork.IsVisible = false;
            subtitle.Text = idleMeta;
        }
        void Stop()
        {
            var activeLoad = cancellation;
            cancellation = null;
            activeLoad?.Cancel();
            activeLoad?.Dispose();
            if (preview is not null)
            {
                preview.Dispose();
                preview = null;
            }
            ResetVisuals();
        }
        void Start()
        {
            if (cancellation is not null || preview is not null) return;
            if (ChatPane.IsDraftAudioEventId(item.EventId)) return;
            if (localVault is not { } vault || mediaQueueChatId is not { Length: 64 } chatId) return;
            var load = new CancellationTokenSource();
            cancellation = load;
            _ = LoadThumbnailAsync(vault, chatId, item.EventId, load);
        }
        async Task LoadThumbnailAsync(EncryptedVault vault, string chatId, string eventId, CancellationTokenSource load)
        {
            try
            {
                CachedAudioPreview? loaded = await ReadCachedAudioPreviewAsync(vault, chatId, eventId, load.Token);
                if (load.IsCancellationRequested || !ReferenceEquals(cancellation, load))
                {
                    loaded?.Dispose();
                    return;
                }
                preview = loaded;
                if (loaded?.Artwork is { } art)
                {
                    artwork.Source = art;
                    artwork.IsVisible = true;
                }
                if (!active && loaded?.Duration is { } duration)
                    subtitle.Text = $"{FormatMediaTime(duration)} · {AttachmentPresentation.Size(item.ByteCount)}";
            }
            catch (OperationCanceledException) when (load.IsCancellationRequested) { }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException or
                Microsoft.Data.Sqlite.SqliteException or System.Security.Cryptography.CryptographicException)
            {
                System.Diagnostics.Trace.TraceWarning($"Queue artwork load failed ({ex.GetType().Name}).");
            }
        }
        button.AttachedToVisualTree += (_, _) => Start();
        button.DetachedFromVisualTree += (_, _) => Stop();
        if (button.IsAttachedToVisualTree()) Start();
        return button;
    }

    private sealed record MediaQueueRow(int Index, AudioPlaybackItem Item, bool Active);
    private void OpenMediaQueue()
    {
        if (mediaQueueItems.Count <= 1) return;
        fullMediaBodyScroll.IsVisible = false;
        fullMediaQueuePanel.IsVisible = true;
        fullMediaCloseButton.IsVisible = false;
        fullMediaTopBackButton.IsVisible = true;
        Dispatcher.UIThread.Post(() => fullMediaTopBackButton.Focus());
    }

    private void CloseMediaQueue()
    {
        if (!fullMediaQueuePanel.IsVisible) return;
        fullMediaQueuePanel.IsVisible = false;
        fullMediaBodyScroll.IsVisible = true;
        fullMediaTopBackButton.IsVisible = false;
        fullMediaCloseButton.IsVisible = true;
    }

    private void OpenMediaPlayer()
    {
        if (!mediaBar.IsVisible) return;
        mediaDismissal?.Reset();
        UpdateFullMediaSeek();
        mediaPlayerOverlay.IsVisible = true;
        UpdateOverlayInteractivity();
        if (OperatingSystem.IsAndroid() && !MotionReduced)
            _ = ViewMotion.EnterAsync(mediaPlayerCard, MotionPrefs.Panel(false), y: 28, initialOpacity: 0.94);
        Dispatcher.UIThread.Post(() => fullMediaCloseButton.Focus());
    }

    private void CloseMediaPlayer()
    {
        if (!mediaPlayerOverlay.IsVisible) return;
        mediaDismissal?.Reset();
        CloseMediaQueue();
        mediaPlayerOverlay.IsVisible = false;
        UpdateOverlayInteractivity();
        Dispatcher.UIThread.Post(() => mediaIdentityButton.Focus());
        QueueVisibleRead();
    }

    internal void HideMediaBar()
    {
        audioQueueRequestVersion++;
        CloseMediaQueue();
        SetMediaArtwork(null);
        UpdateChatAudioPlayback(null, TimeSpan.Zero, TimeSpan.Zero, playing: false);
        mediaLoading = false;
        mediaFailed = false;
        mediaWasPlaying = false;
        mediaQueueItems = [];
        mediaQueueChatId = null;
        mediaQueueIndex = 0;
        mediaQueueList.ItemsSource = null;
        fullMediaLoadingBar.IsVisible = false;
        mediaBar.IsVisible = false;
        mediaDismissal?.Reset();
        mediaPlayerOverlay.IsVisible = false;
        UpdateOverlayInteractivity();
        QueueVisibleRead();
        SetMediaText(mediaTitle, "");
        SetMediaText(fullMediaTitle, "");
        SetMediaText(fullMediaDetail, "");
        SetMediaText(mediaTime, "");
        SetMediaText(fullMediaElapsed, "");
        SetMediaText(fullMediaDuration, "");
        ResetMediaSeek();
        fullMediaSeek.IsEnabled = false;
        mediaProgress.Value = 0;
        mediaSeekInteracting = false;
        mediaProgress.IsIndeterminate = false;
        mediaPlayPauseButton.IsEnabled = true;
        fullMediaPlayPauseButton.IsEnabled = true;
    }

    private void SetMediaArtwork(WriteableBitmap? artwork)
    {
        if (ReferenceEquals(mediaArtwork, artwork)) return;
        fullMediaArtwork.Source = null;
        mediaBarArtwork.Source = null;
        if (mediaArtwork is not null) AttachmentBitmap.ClearAndDispose(mediaArtwork);
        mediaArtwork = artwork;
        fullMediaArtwork.Source = artwork;
        mediaBarArtwork.Source = artwork;
        fullMediaArtwork.IsVisible = artwork is not null;
        mediaBarArtwork.IsVisible = artwork is not null;
        fullMediaCoverFallback.IsVisible = artwork is null;
    }

    private void SetMediaSeekHover(bool hovered)
    {
        mediaSeekHovered = hovered && mediaSeekable;
        if (mediaSeekPointer is not null) return;
        SetMediaTrackExpanded(mediaSeekHovered);
        mediaSeekThumb.IsVisible = mediaSeekHovered;
        if (mediaSeekHovered) PositionMediaSeekThumb(mediaSeekPreviewRatio);
    }

    private void SetMediaTrackExpanded(bool expanded)
    {
        var transitions = MotionReduced ? null : mediaTrackTransitions;
        if (!ReferenceEquals(mediaTrackScale.Transitions, transitions)) mediaTrackScale.Transitions = transitions;
        if (mediaTrackExpanded == expanded) return;
        mediaTrackExpanded = expanded;
        mediaTrackScale.ScaleY = expanded ? 1 : 0.5;
    }

    private void UpdateMediaSeekDrag(double x)
    {
        double width = Math.Max(1, mediaSeekSurface.Bounds.Width);
        double ratio = Math.Clamp(x / width, 0, 1);
        SetMediaTrackExpanded(true);
        mediaSeekThumb.IsVisible = true;
        ShowDockedPosition(TimeSpan.FromSeconds(ratio * mediaTotalSeconds), TimeSpan.FromSeconds(mediaTotalSeconds));
    }

    private void ShowDockedPosition(TimeSpan position, TimeSpan duration, bool animate = false)
    {
        double total = duration.TotalSeconds;
        double ratio = total > 0 ? Math.Clamp(position.TotalSeconds / total, 0, 1) : 0;
        var transitions = animate ? mediaPositionTransitions : null;
        if (!ReferenceEquals(mediaPlaybackScale.Transitions, transitions)) mediaPlaybackScale.Transitions = transitions;
        if (mediaSeekPreviewRatio != ratio)
        {
            mediaSeekPreviewRatio = ratio;
            mediaPlaybackScale.ScaleX = ratio;
        }
        string time = total > 0 ? $"{FormatMediaTime(position)} / {FormatMediaTime(duration)}" : FormatMediaTime(position);
        SetMediaText(mediaTime, time);
        if (mediaSeekThumb.IsVisible) PositionMediaSeekThumb(mediaSeekPreviewRatio);
    }

    private void PositionMediaSeekThumb(double ratio)
    {
        double width = Math.Max(0, mediaSeekSurface.Bounds.Width - mediaSeekThumb.Width);
        double offset = Math.Clamp(ratio, 0, 1) * width;
        if (mediaThumbOffset.X != offset) mediaThumbOffset.X = offset;
    }

    private void ResetMediaSeek()
    {
        var pointer = mediaSeekPointer;
        mediaSeekPointer = null;
        if (pointer?.Captured == mediaSeekSurface) pointer.Capture(null);
        mediaSeekInteracting = false;
        fullMediaSeek.IsEnabled = false;
        mediaSeekSurface.IsEnabled = false;
        mediaSeekHovered = false;
        mediaSeekable = false;
        mediaTotalSeconds = 0;
        mediaPositionShown = TimeSpan.Zero;
        mediaSeekPreviewRatio = 0;
        SetMediaTrackExpanded(false);
        mediaPlaybackScale.Transitions = null;
        mediaPlaybackScale.ScaleX = 0;
        mediaSeekThumb.IsVisible = false;
    }

    private void CommitMediaSeek(Slider slider)
    {
        if (!slider.IsEnabled || updatingMediaSeek) return;
        MediaSeekRequested?.Invoke(TimeSpan.FromSeconds(slider.Value));
    }

    private void RequestMediaPlayOrRetry()
    {
        if (mediaFailed) MediaRetryRequested?.Invoke();
        else MediaTogglePlaybackRequested?.Invoke();
    }

    private static string FormatMediaTime(TimeSpan value)
    {
        if (value < TimeSpan.Zero) value = TimeSpan.Zero;
        return value.TotalHours >= 1
            ? $"{checked((int)value.TotalHours)}:{value.Minutes:00}:{value.Seconds:00}"
            : $"{value.Minutes}:{value.Seconds:00}";
    }
}
