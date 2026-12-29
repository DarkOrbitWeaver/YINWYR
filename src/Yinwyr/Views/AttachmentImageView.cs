using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Yinwyr.Controls;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

internal sealed record AttachmentGalleryItem(string EventId, string Name, string? Caption, AttachmentKind Kind = AttachmentKind.Image);

internal sealed class AttachmentImageView : UserControl, IDisposable
{
    // Viewer pills follow the live theme instead of carrying fixed dark-mode colours.
    private static readonly IBrush OverlaySurface = Palette.Overlay;
    private static readonly IBrush OverlayBorder = Palette.Stroke;
    private static readonly IBrush ViewerInk = Palette.Primary;
    private static readonly IBrush ViewerMuted = Palette.Secondary;
    private static readonly IBrush ViewerFrame = Palette.Inset;
    private static readonly IBrush ViewerFrameActive = Palette.Selected;
    private readonly IReadOnlyList<AttachmentGalleryItem> items;
    private readonly string? albumTitle;
    private readonly Func<int, IProgress<AttachmentProgress>, CancellationToken, Task<DecodedAttachmentImage?>>? loader;
    private readonly Func<int, CancellationToken, Task<WriteableBitmap?>>? thumbnailLoader;
    private readonly bool reduceMotion;
    private readonly List<Task> frameTasks = [];
    private readonly TaskCompletionSource close = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Image image = new()
    {
        IsVisible = false, Stretch = Stretch.Fill,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly ScrollViewer scroll;
    private readonly TextBlock titleText = new()
    {
        FontSize = 13.5, Foreground = ViewerInk, TextTrimming = TextTrimming.CharacterEllipsis,
        MaxLines = 1, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock counterText = new()
    {
        FontSize = 12.5, Foreground = ViewerMuted, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock separator;
    private bool itemTextPending;
    private readonly TextBlock captionText = new()
    {
        FontSize = 13.5, LineHeight = 19, Foreground = ViewerInk,
        TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center
    };
    private readonly Border captionBar;
    private readonly Border loadingPanel;
    private readonly TextBlock loadingText = new()
    {
        FontSize = 13, Foreground = ViewerInk, HorizontalAlignment = HorizontalAlignment.Center,
        TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 320
    };
    private readonly ProgressBar loadingBar = new()
    {
        IsIndeterminate = true, Height = 2, Width = 110, HorizontalAlignment = HorizontalAlignment.Center
    };
    private readonly Button previousButton, nextButton, zoomOutButton, zoomInButton, fitButton, closeButton, retryButton, moreButton;
    private readonly Border zoomBar;
    private readonly Border thumbnailStripHost;
    private readonly Grid topBar;
    private readonly PhotoZoom zoom;
    private readonly TranslateTransform swipeTransform = new();
    private int swipeSlideGeneration;
    private bool swipeSlidePending;
    private readonly DispatcherTimer controlsTimer = new() { Interval = TimeSpan.FromMilliseconds(1100) };
    private readonly DispatcherTimer downloadStatusTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly Border downloadStatusBar;
    private readonly TextBlock downloadStatusText = new() { FontSize = 12.5, Foreground = ViewerInk, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxLines = 2 };
    private bool controlsVisible = true;
    private bool tabbing;
    private bool imageReady;
    private readonly List<Border> thumbnailFrames = [];
    private readonly List<Image> thumbnailImages = [];
    private readonly List<Control> thumbnailPlaceholders = [];
    private readonly HashSet<int> thumbnailsLoading = [];
    private CancellationTokenSource? thumbnailCancellation;
    private WriteableBitmap? bitmap;
    private CancellationTokenSource? loadCancellation;
    private int index;
    private int lastRequestedIndex;
    private bool disposed;
    private readonly Dictionary<int, WriteableBitmap> preloaded = [];
    private readonly Image adjacent = new() { IsHitTestVisible = false, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };
    private readonly TranslateTransform adjacentOffset = new();
    private int adjacentClearGeneration;
    private long lastSwipeAt;
    private readonly Func<int, CancellationToken, Task<DecodedAttachmentImage?>>? cachedFrameLoader;
    private readonly Func<int, IProgress<AttachmentProgress>, CancellationToken, Task<VideoPlayerView?>>? videoLoader;
    private readonly Grid videoStageHost = new() { IsVisible = false };
    private VideoPlayerView? activeVideo;
    private Task activeVideoDispose = Task.CompletedTask;
    private bool playbackSuspended;
    private bool videoDragActive;
    private bool videoDragHorizontal;
    private bool videoDragVertical;
    private long videoDragLastAt;
    private double videoDragLastX, videoDragVelocity;
    private CancellationTokenSource? prefetchCancellation;
    private const long MaxPrefetchedPixels = 4 * 1024 * 1024;

    internal event Action<int>? DownloadRequested;
    internal event Action? DownloadAllRequested;

    public AttachmentImageView(string name, DecodedAttachmentImage decoded, bool reduceMotion = false)
        : this([new AttachmentGalleryItem("", name, null)], 0, null, decoded, null, reduceMotion, null, null, null) { }

    public AttachmentImageView(IReadOnlyList<AttachmentGalleryItem> galleryItems, int startIndex,
        Func<int, CancellationToken, Task<DecodedAttachmentImage?>> load)
        : this(galleryItems, startIndex, (index, _, ct) => load(index, ct), null, null, false, null, null, null) { }

    internal AttachmentImageView(IReadOnlyList<AttachmentGalleryItem> galleryItems, int startIndex,
        Func<int, IProgress<AttachmentProgress>, CancellationToken, Task<DecodedAttachmentImage?>> load,
        Func<int, CancellationToken, Task<WriteableBitmap?>>? thumbnailLoader = null, bool reduceMotion = false,
        Func<int, CancellationToken, Task<DecodedAttachmentImage?>>? cachedFrameLoader = null,
        Func<int, IProgress<AttachmentProgress>, CancellationToken, Task<VideoPlayerView?>>? videoLoader = null,
        string? albumTitle = null)
        : this(galleryItems, startIndex, load, null, thumbnailLoader, reduceMotion, cachedFrameLoader, videoLoader, albumTitle) { }

    private AttachmentImageView(IReadOnlyList<AttachmentGalleryItem> galleryItems, int startIndex,
        Func<int, IProgress<AttachmentProgress>, CancellationToken, Task<DecodedAttachmentImage?>>? load,
        DecodedAttachmentImage? initial, Func<int, CancellationToken, Task<WriteableBitmap?>>? thumbnailLoader,
        bool reduceMotion, Func<int, CancellationToken, Task<DecodedAttachmentImage?>>? cachedFrameLoader,
        Func<int, IProgress<AttachmentProgress>, CancellationToken, Task<VideoPlayerView?>>? videoLoader,
        string? albumTitle)
    {
        if (galleryItems.Count == 0) throw new ArgumentException("Expected at least one media item.", nameof(galleryItems));
        items = galleryItems;
        this.albumTitle = albumTitle;
        loader = load;
        this.thumbnailLoader = thumbnailLoader;
        this.cachedFrameLoader = cachedFrameLoader;
        this.videoLoader = videoLoader;
        this.reduceMotion = reduceMotion;
        index = Math.Clamp(startIndex, 0, items.Count - 1);
        lastRequestedIndex = index;
        Background = Palette.Canvas;
        Focusable = true;
        ClipToBounds = true;
        AutomationProperties.SetName(this, items.Count > 1 ? "Media gallery" : "Media viewer");

        scroll = new ScrollViewer
        {
            Content = image,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            IsScrollChainingEnabled = false
        };
        if (!reduceMotion) scroll.RenderTransform = swipeTransform;
        adjacent.RenderTransform = adjacentOffset;
        zoom = new PhotoZoom(scroll, image, reduceMotion,
            () => !OperatingSystem.IsAndroid() || Environment.TickCount64 - lastSwipeAt >= 400);
        zoom.Pinched += () => { if (controlsVisible) SetControlsVisible(false); };
        zoom.DoubleTapped += () => { if (OperatingSystem.IsAndroid()) SetControlsVisible(false); };

        IPointer? swipePointer = null;
        Point swipeStart = default;
        double swipeOrigin = 0;
        ulong swipePressTime = 0, swipeLastTime = 0;
        double swipeLastX = 0, swipeVelocity = 0;
        bool vertical = false, horizontal = false;
        scroll.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (e.Pointer.Type != PointerType.Touch || !zoom.IsFit || !imageReady || zoom.IsPinching) return;
            CancelSlideOut();
            if (swipePointer is not null)
            {
                swipePointer = null;
                SettleSwipeDrag();
                return;
            }
            vertical = horizontal = false;
            adjacentClearGeneration++;
            swipePointer = e.Pointer;
            swipeStart = e.GetPosition(this);
            swipePressTime = swipeLastTime = e.Timestamp;
            swipeLastX = swipeVelocity = 0;
            StopSwipeTransition();
            swipeOrigin = swipeTransform.X;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        scroll.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            if (swipePointer != e.Pointer) return;
            var delta = e.GetPosition(this) - swipeStart;
            if (!zoom.IsFit || zoom.IsPinching)
            {
                swipePointer = null;
                SettleSwipeDrag();
                return;
            }
            if (!horizontal && !vertical)
            {
                vertical = Math.Abs(delta.Y) > 12 && Math.Abs(delta.Y) > 1.4 * Math.Abs(delta.X);
                horizontal = items.Count > 1 && Math.Abs(delta.X) > 8 && Math.Abs(delta.X) > 1.2 * Math.Abs(delta.Y);
                if (vertical || horizontal)
                {
                    lastSwipeAt = Environment.TickCount64;
                    SetControlsVisible(false);
                }
            }
            if (vertical)
            {
                lastSwipeAt = Environment.TickCount64;
                if (!reduceMotion) swipeTransform.Y = delta.Y;
                e.Handled = true;
            }
            else if (horizontal)
            {
                lastSwipeAt = Environment.TickCount64;
                if (e.Timestamp > swipeLastTime)
                {
                    double speed = (delta.X - swipeLastX) * 1000 / (e.Timestamp - swipeLastTime);
                    swipeVelocity = swipeLastX == 0 ? speed : swipeVelocity * 0.35 + speed * 0.65;
                    swipeLastTime = e.Timestamp;
                    swipeLastX = delta.X;
                }
                if (!reduceMotion)
                {
                    bool atEdge = delta.X > 0 && lastRequestedIndex == 0 ||
                        delta.X < 0 && lastRequestedIndex == items.Count - 1;
                    double distance = atEdge ? delta.X * 0.2 : delta.X;
                    double pageWidth = Math.Max(1, Bounds.Width);
                    swipeTransform.X = Math.Clamp(swipeOrigin + distance, -pageWidth, pageWidth);
                    int direction = swipeTransform.X < 0 ? 1 : -1;
                    adjacentOffset.X = swipeTransform.X + direction * pageWidth;
                    adjacent.Source = preloaded.GetValueOrDefault(lastRequestedIndex + direction);
                }
                e.Handled = true;
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        scroll.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (swipePointer != e.Pointer) return;
            var delta = e.GetPosition(this) - swipeStart;
            if (horizontal || vertical) lastSwipeAt = Environment.TickCount64;
            if (e.Timestamp > swipeLastTime + 90) swipeVelocity = 0;
            else if (e.Timestamp > swipePressTime && e.Timestamp - swipePressTime <= 180 && delta.X * swipeVelocity >= 0)
                swipeVelocity = delta.X * 1000 / (e.Timestamp - swipePressTime);
            bool go = horizontal && HorizontalSwipePager.ShouldCommitSwipe(delta.X, delta.Y, swipeVelocity, Bounds.Width);
            swipePointer = null;
            if (vertical)
            {
                e.Handled = true;
                if (zoom.IsFit && !zoom.IsPinching && Math.Abs(delta.Y) >= Math.Clamp(Bounds.Height * 0.18, 72, 160))
                    Close();
            }
            else if (go)
            {
                e.Handled = true;
                NavigateTo(lastRequestedIndex + (delta.X < 0 ? 1 : -1), fromSwipe: true);
            }
            SettleSwipeDrag();
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        scroll.PointerCaptureLost += (_, e) =>
        {
            if (swipePointer != e.Pointer) return;
            swipePointer = null;
            SettleSwipeDrag();
        };

        closeButton = OperatingSystem.IsAndroid()
            ? RoundButton(Icons.ChevronLeft, "Back", Close, 48)
            : RoundButton(Icons.Close, "Close", Close);
        previousButton = RoundButton(Icons.ChevronLeft, "Previous item", () => NavigateTo(lastRequestedIndex - 1), 44);
        previousButton.HorizontalAlignment = HorizontalAlignment.Left;
        previousButton.VerticalAlignment = VerticalAlignment.Center;
        previousButton.Margin = new Thickness(12, 0, 0, 0);
        nextButton = RoundButton(Icons.ChevronRight, "Next item", () => NavigateTo(lastRequestedIndex + 1), 44);
        nextButton.HorizontalAlignment = HorizontalAlignment.Right;
        nextButton.VerticalAlignment = VerticalAlignment.Center;
        nextButton.Margin = new Thickness(0, 0, 12, 0);
        zoomOutButton = RoundButton(Icons.ZoomOut, "Zoom out", zoom.ZoomOut, 36);
        fitButton = RoundButton(Icons.Fit, "Fit", zoom.Fit, 36);
        zoomInButton = RoundButton(Icons.ZoomIn, "Zoom in", zoom.ZoomIn, 36);
        retryButton = new Button
        {
            Content = "Retry",
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 10, 0, 0)
        };
        retryButton.Classes.Add("secondary");
        AutomationProperties.SetName(retryButton, "Retry item");
        retryButton.Click += (_, _) => TrackFrame(LoadCurrentAsync(requestedIndex: lastRequestedIndex));
        moreButton = RoundButton(Icons.More, "More options", () => { }, OperatingSystem.IsAndroid() ? 48 : 40);
        moreButton.IsVisible = false;
        var downloadMenu = new MenuFlyout();
        var saveItem = new MenuItem { Header = "Download", Icon = Icons.Stroke(Icons.Download, 17, Palette.Secondary) };
        saveItem.Click += (_, _) => DownloadRequested?.Invoke(index);
        downloadMenu.Items.Add(saveItem);
        if (items.Count > 1)
        {
            var saveAll = new MenuItem { Header = $"Download all ({items.Count})", Icon = Icons.Stroke(Icons.Download, 17, Palette.Secondary) };
            saveAll.Click += (_, _) => DownloadAllRequested?.Invoke();
            downloadMenu.Items.Add(saveAll);
        }
        downloadMenu.Closed += (_, _) => { if (!disposed) SetControlsVisible(true); };
        moreButton.Flyout = downloadMenu;
        controlsTimer.Tick += (_, _) => OnControlsTimerTick();

        separator = new TextBlock
        {
            Text = "·", FontSize = 12.5, Foreground = ViewerMuted, VerticalAlignment = VerticalAlignment.Center,
            IsVisible = items.Count > 1
        };
        var titleRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Children = { titleText, separator, counterText }
        };
        var titlePill = new Border
        {
            Background = OverlaySurface, CornerRadius = new CornerRadius(999), Padding = new Thickness(12, 5),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Child = titleRow
        };
        topBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10,
            Margin = new Thickness(14, 12, 14, 0), VerticalAlignment = VerticalAlignment.Top,
            Children = { closeButton, titlePill, moreButton }
        };
        Grid.SetColumn(titlePill, 1);
        Grid.SetColumn(moreButton, 2);

        var zoomRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 2,
            Children = { zoomOutButton, fitButton, zoomInButton }
        };
        zoomBar = new Border
        {
            Background = OverlaySurface, BorderBrush = OverlayBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(999), Padding = new Thickness(4),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 18), Child = zoomRow
        };
        captionBar = new Border
        {
            IsHitTestVisible = false, IsVisible = false, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom, MaxWidth = 720, Margin = new Thickness(16, 0, 16, 78),
            Background = OverlaySurface, CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 8),
            Child = captionText
        };
        downloadStatusBar = new Border
        {
            IsVisible = false, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top, MaxWidth = 360, Margin = new Thickness(16, 68, 16, 0),
            Background = OverlaySurface, BorderBrush = OverlayBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14), Padding = new Thickness(14, 7), Child = downloadStatusText
        };
        downloadStatusTimer.Tick += (_, _) => { downloadStatusTimer.Stop(); downloadStatusBar.IsVisible = false; };
        loadingPanel = new Border
        {
            IsVisible = false, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Background = OverlaySurface,
            CornerRadius = new CornerRadius(12), Padding = new Thickness(16, 12),
            Child = new StackPanel { Spacing = 4, Children = { loadingBar, loadingText, retryButton } }
        };

        var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(12, 0) };
        for (int i = 0; i < items.Count; i++)
        {
            int target = i;
            bool videoItem = items[i].Kind == AttachmentKind.Video;
            var placeholder = Icons.Stroke(videoItem ? Icons.Video : Icons.Image, 16, Palette.Secondary);
            var thumbImage = new Image { Stretch = Stretch.UniformToFill, IsVisible = false };
            var frame = new Border
            {
                Width = 42,
                Height = 42,
                CornerRadius = new CornerRadius(10),
                Background = ViewerFrame,
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(2),
                ClipToBounds = true,
                Child = new Border
                {
                    CornerRadius = new CornerRadius(8), ClipToBounds = true,
                    Child = new Grid { Children = { placeholder, thumbImage } }
                }
            };
            frame.Transitions = new Transitions
            {
                new BrushTransition { Property = Border.BorderBrushProperty, Duration = MotionPrefs.Focus(reduceMotion) }
            };
            thumbnailFrames.Add(frame);
            thumbnailImages.Add(thumbImage);
            thumbnailPlaceholders.Add(placeholder);
            var button = new Button
            {
                Content = frame,
                Width = 50,
                Height = 50,
                Padding = new Thickness(4),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(12),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            button.Classes.Add("icon-btn");
            AutomationProperties.SetName(button, videoItem ? $"View video {items[i].Name}" : $"View {items[i].Name}");
            button.Click += (_, _) => NavigateTo(target);
            strip.Children.Add(button);
        }
        thumbnailStripHost = new Border
        {
            IsVisible = false,
            Background = OverlaySurface,
            BorderBrush = OverlayBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(4, 3),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(16, 0, 16, 12),
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = strip
            }
        };
        thumbnailStripHost.SizeChanged += (_, _) =>
        {
            if (thumbnailStripHost.IsVisible) Dispatcher.UIThread.Post(CenterThumbnail, DispatcherPriority.Loaded);
        };

        if (!reduceMotion) videoStageHost.RenderTransform = swipeTransform;
        var layout = new Grid();
        layout.Children.Add(scroll);
        layout.Children.Add(videoStageHost);
        if (items.Count > 1 && cachedFrameLoader is not null) layout.Children.Add(adjacent);
        layout.Children.Add(downloadStatusBar);
        layout.Children.Add(captionBar);
        layout.Children.Add(loadingPanel);
        layout.Children.Add(topBar);
        layout.Children.Add(previousButton);
        layout.Children.Add(nextButton);
        layout.Children.Add(zoomBar);
        layout.Children.Add(thumbnailStripHost);
        Content = layout;

        AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { Close(); e.Handled = true; return; }
            if (e.Key == Key.Tab)
            {
                tabbing = true;
                SetControlsVisible(true);
                return;
            }
            if (items[index].Kind == AttachmentKind.Video && activeVideo is { } video)
            {
                if (e.Key == Key.Space && tabbing && e.Source is Button) return;
                if (e.Key == Key.Space) { _ = video.TogglePlaybackAsync(); e.Handled = true; }
                else if (e.Key == Key.Left) { _ = video.SeekRelativeAsync(-5); e.Handled = true; }
                else if (e.Key == Key.Right) { _ = video.SeekRelativeAsync(5); e.Handled = true; }
                else if (e.Key is Key.Home or Key.End)
                {
                    _ = video.SeekRelativeAsync(e.Key == Key.Home ? -1_000_000 : 1_000_000);
                    e.Handled = true;
                }
                return;
            }
            if (e.Key == Key.Left && items.Count > 1) { NavigateTo(lastRequestedIndex - 1); e.Handled = true; }
            else if (e.Key == Key.Right && items.Count > 1) { NavigateTo(lastRequestedIndex + 1); e.Handled = true; }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        scroll.AddHandler(InputElement.TappedEvent, (_, e) =>
        {
            if (disposed) return;
            tabbing = false;
            SetControlsVisible(!controlsVisible);
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            if (disposed || e.Pointer.Type != PointerType.Mouse) return;
            tabbing = false;
            SetControlsVisible(true);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        AttachedToVisualTree += (_, _) =>
        {
            SetControlsVisible(true);
            Dispatcher.UIThread.Post(() => Focus());
        };

        UpdateHeader();
        if (items.Count > 1 && thumbnailLoader is not null) LoadAllThumbnails();
        if (initial is not null)
        {
            ShowDecoded(initial);
        }
        else if (loader is not null)
        {
            TrackFrame(LoadCurrentAsync());
        }
    }

    internal void ShowDownloadStatus(string message, bool failed = false)
    {
        if (disposed) return;
        downloadStatusText.Text = message;
        downloadStatusText.Foreground = failed ? Palette.ErrorText : ViewerInk;
        downloadStatusBar.BorderBrush = failed ? Palette.ErrorText : OverlayBorder;
        downloadStatusBar.IsVisible = true;
        downloadStatusTimer.Stop();
        downloadStatusTimer.Interval = TimeSpan.FromSeconds(failed ? 6 : 4);
        downloadStatusTimer.Start();
    }

    private void StopDownloadStatus()
    {
        downloadStatusTimer.Stop();
        downloadStatusBar.IsVisible = false;
    }
    private static Button RoundButton(string icon, string name, Action action, double size = 40)
    {
        var button = new Button
        {
            Content = Icons.Stroke(icon, size >= 44 ? 21 : 18, ViewerInk),
            Width = size, Height = size, MinWidth = size, MinHeight = size, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(size / 2), HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = OverlaySurface, BorderBrush = OverlayBorder, BorderThickness = new Thickness(1)
        };
        button.Classes.Add("icon-btn");
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
        button.Click += (_, _) => action();
        return button;
    }

    private void HighlightThumbnail(int target)
    {
        for (int i = 0; i < thumbnailFrames.Count; i++)
        {
            bool active = i == target;
            thumbnailFrames[i].BorderBrush = active ? ViewerInk : Brushes.Transparent;
            thumbnailFrames[i].Background = active ? ViewerFrameActive : ViewerFrame;
        }
    }

    // The file name and caption describe the item on screen. While another one loads
    // they stay empty, so neither item's text flashes over the other's picture.
    private void ShowItemText(bool pending)
    {
        itemTextPending = pending;
        var item = items[index];
        titleText.Text = items.Count > 1 && !string.IsNullOrWhiteSpace(albumTitle)
            ? albumTitle!
            : pending ? "" : item.Name;
        separator.IsVisible = items.Count > 1 && titleText.Text.Length > 0;
        captionText.Text = pending ? "" : item.Caption ?? "";
        captionBar.IsVisible = captionText.Text.Trim().Length > 0;
    }

    private void UpdateHeader()
    {
        bool video = items[index].Kind == AttachmentKind.Video;
        ShowItemText(pending: false);
        counterText.Text = $"{index + 1} of {items.Count}";
        counterText.IsVisible = items.Count > 1;
        bool hasStrip = items.Count > 1;
        bool touch = OperatingSystem.IsAndroid();
        UpdateNavigationButtons();
        scroll.IsVisible = !video;
        videoStageHost.IsVisible = video;
        controlsTimer.Interval = video ? TimeSpan.FromMilliseconds(2800) : TimeSpan.FromMilliseconds(1100);
        if (video)
        {
            UpdateVideoOverlayMargins();
            captionBar.Margin = new Thickness(16, 0, 16, hasStrip ? 138 : 84);
            zoomBar.Margin = new Thickness(0, 0, 0, 18);
        }
        else
        {
            zoomBar.Margin = new Thickness(0, 0, 0, hasStrip && !touch ? 76 : 18);
            captionBar.Margin = new Thickness(16, 0, 16, hasStrip ? (touch ? 78 : 126) : 78);
        }
        HighlightThumbnail(index);
        if (thumbnailStripHost.IsVisible) Dispatcher.UIThread.Post(CenterThumbnail, DispatcherPriority.Loaded);
        ApplyControlsVisibility();
    }

    internal void EnableDownloads() => moreButton.IsVisible = true;

    internal void Close()
    {
        if (!close.TrySetResult()) return;
        zoom.StopAnimation();
        IsVisible = false;
        controlsTimer.Stop();
        StopDownloadStatus();
        CancelLoad();
        prefetchCancellation?.Cancel();
        thumbnailCancellation?.Cancel();
        _ = StopActiveVideoAsync();
    }

    private void OnControlsTimerTick()
    {
        if (disposed) return;
        if (tabbing || moreButton.Flyout is { IsOpen: true } || items[index].Kind == AttachmentKind.Video &&
            (activeVideo is not { IsPlayingState: true } || activeVideo.IsSeeking))
        {
            controlsTimer.Stop();
            return;
        }
        SetControlsVisible(false);
    }

    private void UpdateNavigationButtons()
    {
        previousButton.IsEnabled = lastRequestedIndex > 0;
        nextButton.IsEnabled = lastRequestedIndex + 1 < items.Count;
    }

    private void SetControlsVisible(bool visible)
    {
        controlsVisible = visible;
        // A hidden button drops its focus, and the viewer's own keys would go with it.
        if (!visible && IsKeyboardFocusWithin && !IsFocused) Focus();
        ApplyControlsVisibility();
        controlsTimer.Stop();
        if (!visible || disposed) return;
        bool video = items[index].Kind == AttachmentKind.Video;
        if (!OperatingSystem.IsAndroid() ||
            video && activeVideo is { IsPlayingState: true } && !activeVideo.IsSeeking)
        {
            controlsTimer.Interval = video ? TimeSpan.FromMilliseconds(2800) : TimeSpan.FromMilliseconds(1100);
            controlsTimer.Start();
        }
    }

    private void ApplyControlsVisibility()
    {
        bool touch = OperatingSystem.IsAndroid();
        bool hasStrip = items.Count > 1;
        bool video = items[index].Kind == AttachmentKind.Video;
        bool hasCaption = !string.IsNullOrWhiteSpace(items[index].Caption);
        topBar.IsVisible = controlsVisible;
        previousButton.IsVisible = controlsVisible && hasStrip && !touch;
        nextButton.IsVisible = controlsVisible && hasStrip && !touch;
        zoomBar.IsVisible = controlsVisible && imageReady && !touch && !video;
        bool showStrip = controlsVisible && hasStrip;
        bool stripOpening = showStrip && !thumbnailStripHost.IsVisible;
        thumbnailStripHost.IsVisible = showStrip;
        if (stripOpening) Dispatcher.UIThread.Post(CenterThumbnail, DispatcherPriority.Loaded);
        captionBar.IsVisible = controlsVisible && hasCaption && !itemTextPending;
        activeVideo?.SetChromeVisible(controlsVisible);
    }

    private void CenterThumbnail()
    {
        if (disposed || !thumbnailStripHost.IsVisible || thumbnailStripHost.Child is not ScrollViewer strip) return;
        var frame = thumbnailFrames[index];
        if (frame.TranslatePoint(new Point(frame.Bounds.Width / 2, 0), strip) is { } center)
            strip.Offset = new Vector(Math.Clamp(strip.Offset.X + center.X - strip.Viewport.Width / 2,
                0, Math.Max(0, strip.Extent.Width - strip.Viewport.Width)), 0);
    }

    private void ShowDecoded(DecodedAttachmentImage decoded)
    {
        var next = AttachmentBitmap.Create(decoded);
        ReplaceBitmap(next);
        loadingPanel.IsVisible = false;
        image.IsVisible = true;
        imageReady = true;
        UpdateHeader();
        SetControlsVisible(true);
        LoadThumbnailIfMissing(index);
    }

    private async Task LoadCurrentAsync(int? requestedIndex = null)
    {
        if ((loader is null && videoLoader is null) || disposed || close.Task.IsCompleted) return;
        int loadIndex = requestedIndex ?? index;
        CancelLoad();
        CancelPrefetch();
        lastRequestedIndex = loadIndex;
        UpdateNavigationButtons();
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        loadCancellation = cancellation;
        adjacentClearGeneration++;
        adjacent.Source = null;
        bool wantsVideo = items[loadIndex].Kind == AttachmentKind.Video;
        await StopActiveVideoAsync();
        if (token.IsCancellationRequested || disposed || !ReferenceEquals(loadCancellation, cancellation))
        {
            if (ReferenceEquals(loadCancellation, cancellation)) loadCancellation = null;
            cancellation.Dispose();
            return;
        }
        WriteableBitmap? prefetched = null;
        if (wantsVideo)
        {
            scroll.IsVisible = false;
            videoStageHost.IsVisible = true;
            loadingText.Text = "Loading video…";
            loadingPanel.IsHitTestVisible = false;
            loadingBar.IsIndeterminate = !reduceMotion;
            loadingBar.Minimum = 0;
            loadingBar.Maximum = 1;
            loadingBar.Value = 0;
            loadingBar.IsVisible = true;
            loadingPanel.IsVisible = true;
            retryButton.IsVisible = false;
            scroll.Opacity = 1;
            imageReady = false;
        }
        else
        {
            videoStageHost.IsVisible = false;
            scroll.IsVisible = true;
            bool cachedReady = preloaded.Remove(loadIndex, out prefetched);
            bool hasVisibleFrame = image.Source is not null && image.IsVisible;
            if (cachedReady)
            {
                loadingBar.IsVisible = false;
                loadingPanel.IsVisible = false;
                retryButton.IsVisible = false;
            }
            else if (hasVisibleFrame)
            {
                // Keep the previously loaded frame intact while the next one loads.
                // Showing the loading overlay immediately makes fast swipes flash.
                loadingText.Text = "Loading photo…";
                loadingPanel.IsHitTestVisible = false;
                loadingBar.IsIndeterminate = !reduceMotion;
                loadingBar.IsVisible = true;
                loadingPanel.IsVisible = false;
                retryButton.IsVisible = false;
                scroll.Opacity = 1;
                _ = RevealSlowLoadAsync(cancellation);
            }
            else
            {
                loadingText.Text = "Loading photo…";
                loadingPanel.IsHitTestVisible = false;
                loadingBar.IsIndeterminate = true;
                loadingBar.Minimum = 0;
                loadingBar.Maximum = 1;
                loadingBar.Value = 0;
                loadingBar.IsVisible = true;
                loadingPanel.IsVisible = true;
                retryButton.IsVisible = false;
                image.IsVisible = false;
            }
            imageReady = hasVisibleFrame;
        }
        ApplyControlsVisibility();
        try
        {
            if (wantsVideo)
            {
                await LoadVideoPageAsync(loadIndex, cancellation, token, new Progress<AttachmentProgress>(update =>
                {
                    if (!token.IsCancellationRequested && !disposed && ReferenceEquals(loadCancellation, cancellation)) UpdateLoadingProgress(update);
                }));
                return;
            }
            if (prefetched is not null)
            {
                ReplaceBitmap(prefetched);
            }
            else
            {
                var progress = new Progress<AttachmentProgress>(update =>
                {
                    if (token.IsCancellationRequested || disposed || !ReferenceEquals(loadCancellation, cancellation)) return;
                    UpdateLoadingProgress(update);
                });
                using var decoded = await loader!(loadIndex, progress, token);
                if (token.IsCancellationRequested || disposed) return;
                if (decoded is null)
                {
                    ShowError("This photo couldn't be loaded.");
                    return;
                }
                var next = AttachmentBitmap.Create(decoded);
                if (token.IsCancellationRequested || disposed)
                {
                    AttachmentBitmap.ClearAndDispose(next);
                    return;
                }
                ReplaceBitmap(next);
            }
            CancelSlideOut();
            index = loadIndex;
            scroll.Opacity = 1;
            loadingPanel.IsVisible = false;
            image.IsVisible = true;
            imageReady = true;
            UpdateHeader();
            LoadThumbnailIfMissing(index);
            PrefetchNeighbors();
            Focus();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidDataException or System.Security.Cryptography.CryptographicException or
            Microsoft.Data.Sqlite.SqliteException)
        {
            if (!token.IsCancellationRequested && !disposed)
                ShowError(wantsVideo
                    ? "This video couldn't be opened. It may be damaged or in an unsupported format."
                    : "This photo couldn't be opened. It may be damaged or in an unsupported format.");
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or IOException or InvalidOperationException or
            OperationCanceledException or TimeoutException)
        {
            if (!token.IsCancellationRequested && !disposed)
                ShowError(wantsVideo
                    ? "Couldn't download this video. Check your connection and try again."
                    : "Couldn't download this photo. Check your connection and try again.");
        }
        finally
        {
            if (ReferenceEquals(loadCancellation, cancellation)) loadCancellation = null;
            cancellation.Dispose();
        }
    }

    private async Task LoadVideoPageAsync(int loadIndex, CancellationTokenSource cancellation, CancellationToken token, IProgress<AttachmentProgress> progress)
    {
        if (videoLoader is null)
        {
            ShowError("Video playback is unavailable.");
            return;
        }
        VideoPlayerView? video = null;
        try
        {
            video = await videoLoader(loadIndex, progress, token);
            if (token.IsCancellationRequested || disposed || !ReferenceEquals(loadCancellation, cancellation))
            {
                if (video is not null) await video.DisposeAsync();
                return;
            }
            if (video is null)
            {
                ShowError("This video couldn't be opened.");
                return;
            }
            // A load that finishes after background must not install an autoplaying surface.
            if (playbackSuspended) video.PauseForBackground();
            activeVideo = video;
            AttachVideoEvents(video);
            videoStageHost.Children.Clear();
            videoStageHost.Children.Add(video);
            index = loadIndex;
            imageReady = false;
            loadingPanel.IsVisible = false;
            loadingBar.IsVisible = false;
            retryButton.IsVisible = false;
            videoStageHost.IsVisible = true;
            scroll.IsVisible = false;
            UpdateHeader();
            UpdateVideoOverlayMargins();
            LoadThumbnailIfMissing(index);
            PrefetchNeighbors();
            Focus();
        }
        catch
        {
            if (video is not null)
            {
                if (ReferenceEquals(activeVideo, video))
                {
                    DetachVideoEvents(video);
                    activeVideo = null;
                    videoStageHost.Children.Remove(video);
                }
                await video.DisposeAsync();
            }
            throw;
        }
    }

    // The counter already names the next photo, so a load that takes a while has to show itself.
    private async Task RevealSlowLoadAsync(CancellationTokenSource cancellation)
    {
        try { await Task.Delay(300, cancellation.Token); }
        catch (OperationCanceledException) { return; }
        if (disposed || !ReferenceEquals(loadCancellation, cancellation)) return;
        scroll.Opacity = 0.45;
        loadingPanel.IsVisible = true;
    }

    private void UpdateLoadingProgress(AttachmentProgress progress)
    {
        if (progress.Phase != AttachmentPhase.Downloading || progress.TotalBytes <= 0) return;
        if (!imageReady) loadingPanel.IsVisible = true;
        loadingPanel.IsHitTestVisible = false;
        int completed = Math.Clamp(progress.CompletedBytes, 0, progress.TotalBytes);
        loadingBar.IsIndeterminate = false;
        loadingBar.Minimum = 0;
        loadingBar.Maximum = progress.TotalBytes;
        loadingBar.Value = completed;
        loadingBar.IsVisible = true;
        loadingText.Text = $"Downloading {AttachmentPresentation.Size(completed)} of {AttachmentPresentation.Size(progress.TotalBytes)}";
    }

    private void ShowError(string message)
    {
        // The previous picture stays on screen, so its own text comes back with it.
        CancelSlideOut();
        if (itemTextPending) ShowItemText(pending: false);
        loadingText.Text = message;
        loadingBar.IsVisible = false;
        loadingPanel.IsVisible = true;
        loadingPanel.IsHitTestVisible = true;
        retryButton.IsVisible = true;
        counterText.Text = $"{index + 1} of {items.Count}";
        HighlightThumbnail(index);
        imageReady = image.Source is not null && image.IsVisible;
        scroll.Opacity = imageReady ? 0.45 : 1;
        ApplyControlsVisibility();
    }

    private void NavigateTo(int target, bool fromSwipe = false)
    {
        if (disposed || close.Task.IsCompleted || loader is null ||
            target < 0 || target >= items.Count || target == lastRequestedIndex)
            return;

        CancelSlideOut();
        zoom.StopAnimation();
        activeVideo?.PauseForBackground();
        counterText.Text = $"{target + 1} of {items.Count}";
        HighlightThumbnail(target);
        if (target == index && image.Source is not null && image.IsVisible)
        {
            CancelLoad();
            lastRequestedIndex = index;
            scroll.Opacity = 1;
            loadingPanel.IsVisible = false;
            imageReady = true;
            UpdateHeader();
            PrefetchNeighbors();
        }
        else
        {
            if (!reduceMotion && image.IsVisible && preloaded.ContainsKey(target) && scroll.Bounds.Width > 0)
            {
                // The cached frame is real image data. Put it on the incoming side
                // of the viewport and finish from the current drag position.
                double pageWidth = scroll.Bounds.Width;
                int direction = target > lastRequestedIndex ? 1 : -1;
                StopSwipeTransition();
                swipeTransform.X = fromSwipe
                    ? Math.Clamp(swipeTransform.X + direction * pageWidth, -pageWidth, pageWidth)
                    : direction * pageWidth;
            }
            else if (!reduceMotion && fromSwipe && image.IsVisible && scroll.Bounds.Width > 0)
            {
                // No cached frame to land on: slide the old photo out and show the loading
                // page instead of letting it spring back under the new counter.
                BeginSlideOutForLoad(target > lastRequestedIndex ? 1 : -1, scroll.Bounds.Width);
            }
            ShowItemText(pending: true);
            TrackFrame(LoadCurrentAsync(target));
        }
        if (!fromSwipe) SettleSwipeDrag();
    }

    private void CancelLoad()
    {
        var cancellation = loadCancellation;
        loadCancellation = null;
        cancellation?.Cancel();
    }

    private void CancelPrefetch()
    {
        var cancellation = prefetchCancellation;
        prefetchCancellation = null;
        cancellation?.Cancel();
        cancellation?.Dispose();
    }

    // A swipe can reuse an adjacent frame from the vault. Only opening an item may fetch it.
    private void PrefetchNeighbors()
    {
        if (cachedFrameLoader is null || disposed || items.Count <= 1) return;
        CancelPrefetch();
        var cancellation = new CancellationTokenSource();
        prefetchCancellation = cancellation;
        if (preloaded.Remove(index, out var ownCached)) AttachmentBitmap.ClearAndDispose(ownCached);
        foreach (int key in preloaded.Keys.Where(k => Math.Abs(k - index) > 1).ToArray())
        {
            AttachmentBitmap.ClearAndDispose(preloaded[key]);
            preloaded.Remove(key);
        }
        TrackFrame(PrefetchNeighborsAsync(index, cancellation.Token));
    }

    private async Task PrefetchNeighborsAsync(int current, CancellationToken token)
    {
        foreach (int target in new[] { current - 1, current + 1 })
        {
            if (token.IsCancellationRequested || disposed) return;
            if (target < 0 || target >= items.Count || preloaded.ContainsKey(target))
                continue;
            if (items[target].Kind == AttachmentKind.Video)
            {
                if (thumbnailLoader is not null) await PrefetchPosterAsync(target, token);
            }
            else await PrefetchAsync(target, token);
        }
    }

    private bool CanKeepPrefetchedFrame(int width, int height) =>
        (long)width * height + preloaded.Values.Sum(bitmap => (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height)
        <= MaxPrefetchedPixels;

    private async Task PrefetchPosterAsync(int target, CancellationToken token)
    {
        if (thumbnailLoader is null) return;
        try
        {
            var next = await thumbnailLoader(target, token);
            if (next is null) return;
            if (token.IsCancellationRequested || disposed || preloaded.ContainsKey(target) ||
                !CanKeepPrefetchedFrame(next.PixelSize.Width, next.PixelSize.Height))
            {
                AttachmentBitmap.ClearAndDispose(next);
                return;
            }
            preloaded[target] = next;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidDataException or System.Security.Cryptography.CryptographicException or
            Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
        {
            System.Diagnostics.Trace.TraceWarning("Could not preload a cached video poster.");
        }
    }

    private async Task PrefetchAsync(int target, CancellationToken token)
    {
        if (cachedFrameLoader is null) return;
        try
        {
            using var decoded = await cachedFrameLoader(target, token);
            if (decoded is null || token.IsCancellationRequested || disposed || preloaded.ContainsKey(target) ||
                !CanKeepPrefetchedFrame(decoded.Width, decoded.Height)) return;
            preloaded[target] = AttachmentBitmap.Create(decoded);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidDataException or System.Security.Cryptography.CryptographicException or
            Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
        {
            System.Diagnostics.Trace.TraceWarning("Could not preload a cached photo.");
        }
    }

    private void AttachVideoEvents(VideoPlayerView video)
    {
        video.UiStateChanged += OnActiveVideoStateChanged;
        video.SurfaceTapped += OnActiveVideoSurfaceTapped;
        video.GestureDragMoved += OnActiveVideoDragMoved;
        video.GestureDragEnded += OnActiveVideoDragEnded;
    }

    private void DetachVideoEvents(VideoPlayerView video)
    {
        video.UiStateChanged -= OnActiveVideoStateChanged;
        video.SurfaceTapped -= OnActiveVideoSurfaceTapped;
        video.GestureDragMoved -= OnActiveVideoDragMoved;
        video.GestureDragEnded -= OnActiveVideoDragEnded;
    }

    private Task StopActiveVideoAsync()
    {
        var video = activeVideo;
        activeVideo = null;
        videoDragActive = videoDragHorizontal = videoDragVertical = false;
        if (video is null) return activeVideoDispose;
        DetachVideoEvents(video);
        videoStageHost.Children.Remove(video);
        activeVideoDispose = DisposeVideoAsync(video);
        return activeVideoDispose;
    }

    private static async Task DisposeVideoAsync(VideoPlayerView video)
    {
        try { await video.DisposeAsync(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            System.Diagnostics.Trace.TraceWarning($"Video close failed ({ex.GetType().Name}).");
        }
    }

    internal void PauseForBackground()
    {
        playbackSuspended = true;
        activeVideo?.PauseForBackground();
    }

    internal void ResumeForForeground() => playbackSuspended = false;

    private void UpdateVideoOverlayMargins()
    {
        if (activeVideo is not { } video) return;
        video.SetBottomMargin(items.Count > 1 ? 70 : 16);
        video.SetStageMargins(64, items.Count > 1 ? 138 : activeVideo is not null && !string.IsNullOrWhiteSpace(items[index].Caption) ? 136 : 84);
    }

    private void OnActiveVideoStateChanged()
    {
        if (disposed || activeVideo is not { } video) return;
        UpdateVideoOverlayMargins();
        if (!video.IsPlayingState || video.IsSeeking)
        {
            if (video.IsSeeking && !controlsVisible) SetControlsVisible(true);
            else if (!video.IsPlayingState && !controlsVisible) SetControlsVisible(true);
            ApplyControlsVisibility();
            return;
        }
        if (controlsVisible && video.IsPlayingState)
        {
            controlsTimer.Stop();
            controlsTimer.Interval = TimeSpan.FromMilliseconds(2800);
            controlsTimer.Start();
        }
    }

    private void OnActiveVideoSurfaceTapped()
    {
        if (disposed || activeVideo is null) return;
        if (activeVideo.IsPlayingState) SetControlsVisible(!controlsVisible);
        else SetControlsVisible(true);
    }

    private void OnActiveVideoDragMoved(Vector delta)
    {
        if (disposed || activeVideo is null || items[index].Kind != AttachmentKind.Video) return;
        if (!videoDragActive)
        {
            videoDragActive = true;
            videoDragHorizontal = videoDragVertical = false;
            videoDragLastAt = 0;
            videoDragLastX = videoDragVelocity = 0;
            adjacentClearGeneration++;
            StopSwipeTransition();
        }
        if (!videoDragHorizontal && !videoDragVertical)
        {
            videoDragVertical = delta.Y > 12 && delta.Y > 1.4 * Math.Abs(delta.X);
            videoDragHorizontal = items.Count > 1 && !videoDragVertical &&
                Math.Abs(delta.X) > 8 && Math.Abs(delta.X) > 1.2 * Math.Abs(delta.Y);
            if (videoDragVertical || videoDragHorizontal)
            {
                lastSwipeAt = Environment.TickCount64;
                SetControlsVisible(false);
            }
        }
        if (videoDragVertical)
        {
            if (!reduceMotion) swipeTransform.Y = Math.Max(0, delta.Y);
            return;
        }
        if (!videoDragHorizontal) return;
        long dragNow = Environment.TickCount64;
        if (videoDragLastAt > 0 && dragNow > videoDragLastAt)
        {
            double speed = (delta.X - videoDragLastX) * 1000 / (dragNow - videoDragLastAt);
            videoDragVelocity = videoDragLastX == 0 ? speed : videoDragVelocity * 0.35 + speed * 0.65;
        }
        videoDragLastAt = dragNow;
        videoDragLastX = delta.X;
        if (reduceMotion) return;
        bool atEdge = delta.X > 0 && lastRequestedIndex == 0 ||
            delta.X < 0 && lastRequestedIndex == items.Count - 1;
        double distance = atEdge ? delta.X * 0.2 : delta.X;
        double pageWidth = Math.Max(1, Bounds.Width);
        swipeTransform.X = Math.Clamp(distance, -pageWidth, pageWidth);
        int direction = swipeTransform.X < 0 ? 1 : -1;
        adjacentOffset.X = swipeTransform.X + direction * pageWidth;
        adjacent.Source = preloaded.GetValueOrDefault(lastRequestedIndex + direction);
    }

    private void OnActiveVideoDragEnded(Vector delta)
    {
        if (!videoDragActive) return;
        bool horizontal = videoDragHorizontal, vertical = videoDragVertical;
        videoDragActive = videoDragHorizontal = videoDragVertical = false;
        lastSwipeAt = Environment.TickCount64;
        if (Environment.TickCount64 - videoDragLastAt > 90) videoDragVelocity = 0;
        if (vertical)
        {
            if (Math.Abs(delta.Y) >= Math.Clamp(Bounds.Height * 0.18, 72, 160))
            {
                Close();
                return;
            }
        }
        else if (horizontal && HorizontalSwipePager.ShouldCommitSwipe(delta.X, delta.Y, videoDragVelocity, Bounds.Width))
        {
            NavigateTo(lastRequestedIndex + (delta.X < 0 ? 1 : -1), fromSwipe: true);
            SettleSwipeDrag();
            return;
        }
        SetControlsVisible(true);
        SettleSwipeDrag();
    }
    // A committed swipe to an item with no cached frame slides the old photo out and
    // lands on the loading page instead of sliding the old photo back to the centre.
    private void BeginSlideOutForLoad(int direction, double pageWidth)
    {
        StopSwipeTransition();
        swipeSlidePending = true;
        int generation = ++swipeSlideGeneration;
        TimeSpan duration = MotionPrefs.GalleryIn(false);
        swipeTransform.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = TranslateTransform.XProperty,
                Duration = duration,
                Easing = new CubicEaseOut()
            }
        };
        swipeTransform.X = -direction * pageWidth;
        if (TopLevel.GetTopLevel(this) is not { } top)
        {
            FinishSlideOut(generation);
            return;
        }
        TimeSpan? started = null;
        void Frame(TimeSpan now)
        {
            if (generation != swipeSlideGeneration || disposed) return;
            started ??= now;
            if (now - started.Value < duration)
            {
                top.RequestAnimationFrame(Frame);
                return;
            }
            FinishSlideOut(generation);
        }
        top.RequestAnimationFrame(Frame);
    }

    private void FinishSlideOut(int generation)
    {
        if (generation != swipeSlideGeneration || disposed || !swipeSlidePending) return;
        swipeSlidePending = false;
        swipeTransform.Transitions = null;
        swipeTransform.X = swipeTransform.Y = 0;
        if (loadCancellation is not null)
        {
            // The next frame has not arrived yet: show the loading page.
            image.IsVisible = false;
            imageReady = false;
            scroll.Opacity = 1;
            loadingText.Text = "Loading photo…";
            loadingPanel.IsVisible = true;
        }
    }

    private void CancelSlideOut()
    {
        if (!swipeSlidePending) return;
        swipeSlidePending = false;
        swipeSlideGeneration++;
        swipeTransform.Transitions = null;
        swipeTransform.X = swipeTransform.Y = 0;
    }

    private void StopSwipeTransition()
    {
        if (reduceMotion) return;
        double offset = swipeTransform.X, verticalOffset = swipeTransform.Y;
        double adjacentX = adjacentOffset.X;
        swipeTransform.Transitions = null;
        swipeTransform.X = offset;
        swipeTransform.Y = verticalOffset;
        adjacentOffset.Transitions = null;
        adjacentOffset.X = adjacentX;
    }

    private void SettleSwipeDrag()
    {
        if (swipeSlidePending) return;
        if (reduceMotion || disposed || close.Task.IsCompleted)
        {
            adjacentClearGeneration++;
            adjacent.Source = null;
            adjacentOffset.Transitions = null;
            adjacentOffset.X = 0;
            return;
        }
        StopSwipeTransition();
        if (Math.Abs(swipeTransform.X) < 0.01 && Math.Abs(swipeTransform.Y) < 0.01)
        {
            swipeTransform.Y = swipeTransform.X = 0;
            adjacentClearGeneration++;
            adjacent.Source = null;
            adjacentOffset.Transitions = null;
            adjacentOffset.X = 0;
            return;
        }
        var settle = new Transitions
        {
            new DoubleTransition
            {
                Property = TranslateTransform.YProperty,
                Duration = MotionPrefs.GalleryIn(false),
                Easing = new CubicEaseOut()
            },
            new DoubleTransition
            {
                Property = TranslateTransform.XProperty,
                Duration = MotionPrefs.GalleryIn(false),
                Easing = new CubicEaseOut()
            }
        };
        swipeTransform.Transitions = settle;
        swipeTransform.Y = swipeTransform.X = 0;
        if (adjacent.Source is not null)
        {
            double pageWidth = Math.Max(1, Bounds.Width);
            adjacentOffset.Transitions = new Transitions
            {
                new DoubleTransition
                {
                    Property = TranslateTransform.XProperty,
                    Duration = MotionPrefs.GalleryIn(false),
                    Easing = new CubicEaseOut()
                }
            };
            adjacentOffset.X = adjacentOffset.X >= 0 ? pageWidth : -pageWidth;
            ClearAdjacentLater();
        }
        else
        {
            adjacentOffset.Transitions = null;
            adjacentOffset.X = 0;
        }
    }

    private void ClearAdjacentLater()
    {
        int generation = ++adjacentClearGeneration;
        if (TopLevel.GetTopLevel(this) is not { } top)
        {
            adjacent.Source = null;
            return;
        }
        TimeSpan? started = null;
        double delay = MotionPrefs.GalleryIn(false).TotalMilliseconds + 24;
        void Frame(TimeSpan now)
        {
            if (generation != adjacentClearGeneration || disposed) return;
            started ??= now;
            if ((now - started.Value).TotalMilliseconds < delay)
            {
                top.RequestAnimationFrame(Frame);
                return;
            }
            adjacent.Source = null;
            adjacentOffset.Transitions = null;
            adjacentOffset.X = 0;
        }
        top.RequestAnimationFrame(Frame);
    }

    private void LoadAllThumbnails()
    {
        thumbnailCancellation?.Cancel();
        thumbnailCancellation?.Dispose();
        thumbnailCancellation = new CancellationTokenSource();
        if (thumbnailLoader is null) return;
        for (int i = 0; i < items.Count; i++) TrackFrame(LoadThumbnailAsync(i, thumbnailCancellation.Token));
    }

    private void LoadThumbnailIfMissing(int itemIndex)
    {
        if (thumbnailLoader is null || itemIndex < 0 || itemIndex >= items.Count ||
            thumbnailImages[itemIndex].Source is not null) return;
        var token = thumbnailCancellation?.Token ?? CancellationToken.None;
        TrackFrame(LoadThumbnailAsync(itemIndex, token));
    }

    private async Task LoadThumbnailAsync(int itemIndex, CancellationToken ct)
    {
        if (thumbnailLoader is null || !thumbnailsLoading.Add(itemIndex)) return;
        try
        {
            WriteableBitmap? next = await thumbnailLoader(itemIndex, ct);
            if (next is null) return;
            if (ct.IsCancellationRequested || disposed || itemIndex < 0 || itemIndex >= thumbnailImages.Count)
            {
                AttachmentBitmap.ClearAndDispose(next);
                return;
            }
            var old = thumbnailImages[itemIndex].Source as WriteableBitmap;
            thumbnailImages[itemIndex].Source = next;
            thumbnailImages[itemIndex].IsVisible = true;
            thumbnailPlaceholders[itemIndex].IsVisible = false;
            if (old is not null) AttachmentBitmap.ClearAndDispose(old);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidDataException or IOException or InvalidOperationException or
            System.Security.Cryptography.CryptographicException or Microsoft.Data.Sqlite.SqliteException)
        {
            System.Diagnostics.Trace.TraceWarning($"Media thumbnail load failed ({ex.GetType().Name}).");
        }
        finally
        {
            thumbnailsLoading.Remove(itemIndex);
        }
    }

    private void ReplaceBitmap(WriteableBitmap next)
    {
        var previous = bitmap;
        bitmap = next;
        zoom.Show(next);
        if (previous is not null) AttachmentBitmap.ClearAndDispose(previous);
    }

    private void TrackFrame(Task task)
    {
        for (int i = frameTasks.Count - 1; i >= 0; i--)
        {
            var pending = frameTasks[i];
            if (!pending.IsCompleted) continue;
            if (pending.IsFaulted) _ = pending.Exception;
            frameTasks.RemoveAt(i);
        }
        if (!task.IsCompleted)
        {
            frameTasks.Add(task);
            return;
        }
        if (task.IsFaulted) _ = task.Exception;
    }

    public async Task WaitForCloseAsync(CancellationToken ct)
    {
        try { await close.Task.WaitAsync(ct); }
        finally
        {
            // The workspace can dispose the vault as soon as this operation returns.
            Close();
            await StopActiveVideoAsync();
            var drained = Task.WhenAll(frameTasks);
            _ = drained.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            await Task.WhenAny(drained, Task.Delay(120));
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        zoom.StopAnimation();
        adjacentClearGeneration++;
        controlsTimer.Stop();
        StopDownloadStatus();
        _ = StopActiveVideoAsync();
        thumbnailCancellation?.Cancel();
        thumbnailCancellation?.Dispose();
        thumbnailCancellation = null;
        foreach (var thumb in thumbnailImages)
        {
            if (thumb.Source is WriteableBitmap thumbBitmap)
            {
                thumb.Source = null;
                AttachmentBitmap.ClearAndDispose(thumbBitmap);
            }
        }
        CancelLoad();
        CancelPrefetch();
        swipeTransform.Transitions = null;
        scroll.RenderTransform = null;
        adjacent.Source = null;
        foreach (var pending in preloaded.Values) AttachmentBitmap.ClearAndDispose(pending);
        preloaded.Clear();
        image.Source = null;
        if (bitmap is not null)
        {
            AttachmentBitmap.ClearAndDispose(bitmap);
            bitmap = null;
        }
        close.TrySetResult();
    }
}
