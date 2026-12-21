using System.IO;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Yinwyr.Controls;

namespace Yinwyr.Views;

internal sealed class AspectRatioPanel : Panel
{
    private double aspectRatio = 16d / 9d;

    public double AspectRatio
    {
        get => aspectRatio;
        set
        {
            if (value <= 0 || Math.Abs(value - aspectRatio) < 0.001) return;
            aspectRatio = value;
            InvalidateMeasure();
            InvalidateArrange();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var childSize = double.IsInfinity(availableSize.Width) || double.IsInfinity(availableSize.Height)
            ? new Size(0, 0)
            : availableSize;
        foreach (var child in Children) child.Measure(childSize);
        return childSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (finalSize.Width <= 0 || finalSize.Height <= 0) return finalSize;
        double width = finalSize.Width;
        double height = width / aspectRatio;
        if (height > finalSize.Height)
        {
            height = finalSize.Height;
            width = height * aspectRatio;
        }
        var rect = new Rect((finalSize.Width - width) / 2, (finalSize.Height - height) / 2, width, height);
        foreach (var child in Children) child.Arrange(rect);
        return finalSize;
    }
}

internal sealed class VideoPlayerView : UserControl, IAsyncDisposable
{
    private static readonly IBrush OverlaySurface = Palette.Overlay;
    private static readonly IBrush OverlayBorder = Palette.Stroke;
    private static readonly IBrush ViewerInk = Palette.Primary;
    private static readonly IBrush ViewerMuted = Palette.Secondary;

    private readonly IVideoPlaybackSession session;
    private readonly bool embedded;
    private readonly Func<bool>? canAutoplay;
    private readonly AspectRatioPanel stage = new() { AspectRatio = 16d / 9d };
    private readonly Border stageFrame;
    private readonly Border loadingPanel;
    private readonly TextBlock loadingText = new()
    {
        FontSize = 13, Foreground = ViewerInk, TextAlignment = TextAlignment.Center,
        TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center
    };
    private readonly ProgressBar loadingProgress = new()
    {
        IsIndeterminate = true, Height = 2, Width = 120, Foreground = ViewerInk, Background = Palette.Divider,
        HorizontalAlignment = HorizontalAlignment.Center, IsVisible = true
    };
    private readonly Button closeButton;
    private readonly Button transportPlayButton;
    private readonly Button centerPlayButton;
    private readonly Border transport;
    private readonly Border seekTrack = new()
    {
        Height = 36, Background = Brushes.Transparent, Focusable = true,
        Cursor = new Cursor(StandardCursorType.Hand), VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Grid seekSurface = new();
    private readonly Border seekFill = new()
    {
        Height = 4, Background = ViewerInk, CornerRadius = new CornerRadius(2),
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false, Width = 0
    };
    private readonly Border seekThumb = new()
    {
        Width = 14, Height = 14, CornerRadius = new CornerRadius(7), Background = ViewerInk,
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false, IsVisible = false
    };
    private readonly TranslateTransform seekThumbOffset = new();
    private readonly TextBlock elapsedText = new()
    {
        Text = "0:00", FontSize = 12.5, Foreground = ViewerMuted, VerticalAlignment = VerticalAlignment.Center,
        MinWidth = 30
    };
    private readonly TextBlock durationText = new()
    {
        Text = "0:00", FontSize = 12.5, Foreground = ViewerMuted, VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 30
    };
    private readonly DispatcherTimer progressTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly TaskCompletionSource close = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IPointer? seekPointer;
    private bool draggingSeek;
    private bool closeRequested;
    private bool playWhenReady;
    private bool disposed;
    private bool embeddedChromeVisible = true;
    private string? playbackError;
    private double displayedRatio;

    internal event Action? UiStateChanged;
    internal event Action? SurfaceTapped;
    internal event Action<Vector>? GestureDragMoved;
    internal event Action<Vector>? GestureDragEnded;

    internal bool IsSeeking => draggingSeek;
    internal bool IsPlayingState => IsReadyState && session.IsPlaying;
    internal bool IsReadyState => !disposed && session.IsReady && (session.Error ?? playbackError) is null;

    public VideoPlayerView(string name, IVideoPlaybackHost host, byte[] bytes, CancellationToken ct, bool playOnOpen,
        bool embedded = false, Func<bool>? canAutoplay = null)
    {
        this.embedded = embedded;
        this.canAutoplay = canAutoplay;
        playWhenReady = playOnOpen;
        session = host.Open(bytes, name, ct);
        Background = embedded ? Brushes.Transparent : Palette.MediaBackdrop;
        Focusable = true;
        ClipToBounds = true;
        AutomationProperties.SetName(this, "Video player");

        stage.Children.Add(session.View);
        stageFrame = new Border
        {
            Background = embedded ? Brushes.Transparent : Palette.MediaBackdrop, ClipToBounds = true,
            Margin = embedded ? new Thickness(0, 64, 0, 84) : new Thickness(0, 58, 0, 68), Child = stage
        };

        loadingPanel = new Border
        {
            Background = OverlaySurface, BorderBrush = OverlayBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14), Padding = new Thickness(16, 10), MaxWidth = 300,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel { Spacing = 9, Children = { loadingText, loadingProgress } }
        };
        loadingText.Text = "Opening video…";

        closeButton = ViewerButton(
            OperatingSystem.IsAndroid() ? Icons.ChevronLeft : Icons.Close,
            OperatingSystem.IsAndroid() ? "Back" : "Close video",
            OperatingSystem.IsAndroid() ? 48 : 40, true);
        closeButton.Click += (_, _) => RequestClose();

        double playSize = OperatingSystem.IsAndroid() ? 72 : 64;
        centerPlayButton = new Button
        {
            Width = playSize, Height = playSize, MinWidth = playSize, MinHeight = playSize,
            Padding = new Thickness(0), CornerRadius = new CornerRadius(playSize / 2),
            Background = Palette.VoicePlaySurface, BorderBrush = Palette.VoicePlayBorder,
            BorderThickness = new Thickness(1.5),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            Content = Icons.Stroke(Icons.Play, OperatingSystem.IsAndroid() ? 28 : 24, Palette.VoicePlayInk, 2),
            IsVisible = false
        };
        AutomationProperties.SetName(centerPlayButton, "Play video");
        ToolTip.SetTip(centerPlayButton, "Play");
        centerPlayButton.Click += (_, _) => _ = TogglePlaybackAsync();

        double transportSize = OperatingSystem.IsAndroid() ? 48 : 40;
        transportPlayButton = ViewerButton(Icons.Play, "Play video", transportSize, true);
        transportPlayButton.Click += (_, _) => _ = TogglePlaybackAsync();

        if (session is not IVideoGestureSource) session.ToggleRequested += OnToggleRequested;
        seekThumb.RenderTransform = seekThumbOffset;
        seekSurface.Children.Add(new Border
        {
            Height = 4, Background = Palette.Divider, CornerRadius = new CornerRadius(2),
            VerticalAlignment = VerticalAlignment.Center
        });
        seekSurface.Children.Add(seekFill);
        seekSurface.Children.Add(seekThumb);
        seekTrack.Child = seekSurface;
        seekTrack.SizeChanged += (_, _) => UpdateSeekVisual(displayedRatio);
        seekTrack.PointerPressed += (_, e) =>
        {
            if (!CanSeek()) return;
            var point = e.GetCurrentPoint(seekTrack);
            if (e.Pointer.Type == PointerType.Mouse && !point.Properties.IsLeftButtonPressed) return;
            seekPointer = e.Pointer;
            e.Pointer.Capture(seekTrack);
            draggingSeek = true;
            PreviewSeek(point.Position.X);
            e.Handled = true;
        };
        seekTrack.PointerMoved += (_, e) =>
        {
            if (seekPointer != e.Pointer) return;
            PreviewSeek(e.GetPosition(seekTrack).X);
            e.Handled = true;
        };
        seekTrack.PointerReleased += (_, e) =>
        {
            if (seekPointer != e.Pointer) return;
            PreviewSeek(e.GetPosition(seekTrack).X);
            double target = displayedRatio * session.Duration.TotalSeconds;
            seekPointer = null;
            draggingSeek = false;
            e.Pointer.Capture(null);
            _ = SeekToAsync(TimeSpan.FromSeconds(target));
            e.Handled = true;
        };
        seekTrack.PointerCaptureLost += (_, _) =>
        {
            if (seekPointer is null) return;
            seekPointer = null;
            draggingSeek = false;
            UpdateProgress(session.Position);
        };
        seekTrack.KeyDown += (_, e) =>
        {
            if (!CanSeek() || e.Key is not (Key.Left or Key.Right or Key.Home or Key.End)) return;
            double target = e.Key switch
            {
                Key.Left => session.Position.TotalSeconds - 5,
                Key.Right => session.Position.TotalSeconds + 5,
                Key.Home => 0,
                Key.End => session.Duration.TotalSeconds,
                _ => session.Position.TotalSeconds
            };
            _ = SeekToAsync(TimeSpan.FromSeconds(Math.Clamp(target, 0, session.Duration.TotalSeconds)));
            e.Handled = true;
        };
        AutomationProperties.SetName(seekTrack, "Seek video");
        ToolTip.SetTip(seekTrack, "Drag to seek");

        var transportGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"),
            ColumnSpacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { transportPlayButton, elapsedText, seekTrack, durationText }
        };
        Grid.SetColumn(elapsedText, 1);
        Grid.SetColumn(seekTrack, 2);
        Grid.SetColumn(durationText, 3);
        transport = new Border
        {
            Background = OverlaySurface, BorderBrush = OverlayBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16), Padding = new Thickness(10, 6),
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(16, 0, 16, 18), Child = transportGrid
        };

        var layout = new Grid();
        layout.Children.Add(stageFrame);
        layout.Children.Add(loadingPanel);
        layout.Children.Add(centerPlayButton);
        if (!embedded)
        {
            var title = new TextBlock
            {
                Text = name, FontSize = 13.5, Foreground = ViewerInk, MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
            };
            var titlePill = new Border
            {
                Background = OverlaySurface, BorderBrush = OverlayBorder, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(999), Padding = new Thickness(12, 5), MaxWidth = 320,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Child = title
            };
            var topBar = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10,
                Margin = new Thickness(14, 12, 14, 0), VerticalAlignment = VerticalAlignment.Top,
                Children = { closeButton, titlePill, new Border { Width = closeButton.Width, Height = closeButton.Height } }
            };
            Grid.SetColumn(titlePill, 1);
            Grid.SetColumn(topBar.Children[2], 2);
            layout.Children.Add(topBar);

            AddHandler(InputElement.KeyDownEvent, (_, e) =>
            {
                if (e.Key == Key.Escape) { RequestClose(); e.Handled = true; }
                else if (e.Key == Key.Space) { _ = TogglePlaybackAsync(); e.Handled = true; }
                else if (e.Key is Key.Left or Key.Right && CanSeek())
                {
                    _ = SeekRelativeAsync(e.Key == Key.Left ? -5 : 5);
                    e.Handled = true;
                }
            }, RoutingStrategies.Tunnel);
        }
        layout.Children.Add(transport);
        Content = layout;

        progressTimer.Tick += (_, _) =>
        {
            if (!disposed && !draggingSeek && session.IsReady) UpdateProgress(session.Position);
        };
        session.StateChanged += OnSessionStateChanged;
        if (session is IVideoGestureSource gestures)
        {
            gestures.DragMoved += OnGestureDragMoved;
            gestures.DragEnded += OnGestureDragEnded;
            gestures.Tapped += OnGestureTapped;
        }
        AttachedToVisualTree += (_, _) =>
        {
            if (!embedded) Dispatcher.UIThread.Post(() => Focus());
            UpdateState();
        };
        DetachedFromVisualTree += (_, _) => progressTimer.Stop();
        UpdateState();
    }

    public void PauseForBackground()
    {
        playWhenReady = false;
        if (!closeRequested) session.Pause();
    }

    internal void SetEmbeddedChromeVisible(bool visible)
    {
        if (!embedded) return;
        embeddedChromeVisible = visible;
        ApplyChromeVisibility();
    }

    internal void SetEmbeddedBottomMargin(double bottom)
    {
        if (!embedded) return;
        var margin = transport.Margin;
        double next = Math.Max(0, bottom);
        if (Math.Abs(margin.Bottom - next) > 0.1)
            transport.Margin = new Thickness(margin.Left, margin.Top, margin.Right, next);
    }

    internal void SetEmbeddedStageMargins(double top, double bottom)
    {
        if (!embedded) return;
        var margin = stageFrame.Margin;
        top = Math.Max(0, top);
        bottom = Math.Max(0, bottom);
        if (Math.Abs(margin.Top - top) > 0.1 || Math.Abs(margin.Bottom - bottom) > 0.1)
            stageFrame.Margin = new Thickness(margin.Left, top, margin.Right, bottom);
    }

    internal Task TogglePlaybackAsync()
    {
        if (!session.IsReady || (session.Error ?? playbackError) is not null) return Task.CompletedTask;
        return TogglePlaybackCoreAsync();
    }

    private async Task TogglePlaybackCoreAsync()
    {
        try
        {
            playbackError = null;
            if (session.IsPlaying) session.Pause();
            else await session.PlayAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or ObjectDisposedException)
        {
            playbackError = "This video couldn't be played.";
        }
        UpdateState();
    }

    internal Task SeekRelativeAsync(double seconds)
    {
        if (!CanSeek()) return Task.CompletedTask;
        double target = Math.Clamp(session.Position.TotalSeconds + seconds, 0, session.Duration.TotalSeconds);
        return SeekToAsync(TimeSpan.FromSeconds(target));
    }

    public async Task WaitForCloseAsync(CancellationToken ct)
    {
        try { await close.Task.WaitAsync(ct); }
        finally
        {
            RequestClose();
            await DisposeAsync();
        }
    }

    private void OnSessionStateChanged()
    {
        if (disposed) return;
        if (Dispatcher.UIThread.CheckAccess()) UpdateState();
        else Dispatcher.UIThread.Post(UpdateState);
    }

    private void OnGestureDragMoved(double x, double y) => GestureDragMoved?.Invoke(new Vector(x, y));
    private void OnGestureDragEnded(double x, double y) => GestureDragEnded?.Invoke(new Vector(x, y));

    private void OnGestureTapped(double x, double y)
    {
        if (disposed) return;
        if (!embedded)
        {
            _ = TogglePlaybackCoreAsync();
            return;
        }
        if (IsReadyState && !session.IsPlaying)
        {
            _ = TogglePlaybackCoreAsync();
            return;
        }
        SurfaceTapped?.Invoke();
    }

    private void ApplyChromeVisibility()
    {
        bool ready = IsReadyState;
        bool playing = ready && session.IsPlaying;
        transport.IsVisible = !embedded || embeddedChromeVisible;
        centerPlayButton.IsVisible = ready && !playing && (!embedded || embeddedChromeVisible);
    }

    private void UpdateState()
    {
        if (disposed) return;
        string? error = session.Error ?? playbackError;
        bool ready = session.IsReady && error is null;
        if (error is not null)
        {
            loadingText.Text = error;
            loadingProgress.IsVisible = false;
            loadingPanel.IsVisible = true;
        }
        else if (!ready)
        {
            loadingText.Text = "Opening video…";
            loadingProgress.IsVisible = true;
            loadingPanel.IsVisible = true;
        }
        else
        {
            loadingPanel.IsVisible = false;
        }
        if (session.VideoWidth > 0 && session.VideoHeight > 0)
            stage.AspectRatio = (double)session.VideoWidth / session.VideoHeight;
        if (ready && playWhenReady && !closeRequested)
        {
            playWhenReady = false;
            if (canAutoplay?.Invoke() != false)
            {
                _ = TogglePlaybackCoreAsync();
                return;
            }
        }
        progressTimer.IsEnabled = ready && session.IsPlaying && !closeRequested;
        session.View.IsVisible = error is null;
        bool playing = ready && session.IsPlaying;
        transportPlayButton.Content = Icons.Stroke(playing ? Icons.Pause : Icons.Play,
            OperatingSystem.IsAndroid() ? 22 : 19, Palette.Canvas);
        AutomationProperties.SetName(transportPlayButton, playing ? "Pause video" : "Play video");
        ToolTip.SetTip(transportPlayButton, playing ? "Pause" : "Play");
        AutomationProperties.SetName(centerPlayButton, "Play video");
        if (ready)
        {
            seekThumb.IsVisible = true;
            UpdateProgress(draggingSeek ? TimeSpan.FromSeconds(displayedRatio * session.Duration.TotalSeconds) : session.Position);
        }
        else
        {
            seekThumb.IsVisible = false;
            elapsedText.Text = "0:00";
            durationText.Text = "0:00";
        }
        ApplyChromeVisibility();
        UiStateChanged?.Invoke();
    }

    private bool CanSeek() => !disposed && session.IsReady && session.Error is null && session.Duration > TimeSpan.Zero;

    private void PreviewSeek(double x)
    {
        double width = seekTrack.Bounds.Width;
        if (width <= 0 || session.Duration <= TimeSpan.Zero) return;
        double ratio = Math.Clamp(x / width, 0, 1);
        UpdateProgress(TimeSpan.FromSeconds(ratio * session.Duration.TotalSeconds));
    }

    private void UpdateProgress(TimeSpan position)
    {
        double total = Math.Max(0, session.Duration.TotalSeconds);
        double elapsed = Math.Clamp(position.TotalSeconds, 0, total);
        displayedRatio = total > 0 ? elapsed / total : 0;
        UpdateSeekVisual(displayedRatio);
        elapsedText.Text = FormatTime(TimeSpan.FromSeconds(elapsed));
        durationText.Text = FormatTime(session.Duration);
        string help = $"{elapsedText.Text} of {durationText.Text}";
        if (AutomationProperties.GetHelpText(seekTrack) != help) AutomationProperties.SetHelpText(seekTrack, help);
    }

    private void UpdateSeekVisual(double ratio)
    {
        double width = seekTrack.Bounds.Width;
        if (width <= 0) return;
        ratio = Math.Clamp(ratio, 0, 1);
        seekFill.Width = width * ratio;
        seekThumbOffset.X = Math.Clamp(width * ratio - 7, 0, Math.Max(0, width - 14));
    }

    private void OnToggleRequested()
    {
        if (embedded) SurfaceTapped?.Invoke();
        else _ = TogglePlaybackCoreAsync();
    }

    private async Task SeekToAsync(TimeSpan position)
    {
        if (!CanSeek()) return;
        try
        {
            await session.SeekAsync(position);
            playbackError = null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or ObjectDisposedException)
        {
            playbackError = "This video couldn't seek.";
        }
        UpdateState();
    }

    internal void RequestClose()
    {
        if (closeRequested) return;
        closeRequested = true;
        progressTimer.Stop();
        session.Pause();
        close.TrySetResult();
    }

    private static string FormatTime(TimeSpan value)
    {
        if (value < TimeSpan.Zero) value = TimeSpan.Zero;
        return value.TotalHours >= 1
            ? $"{(int)value.TotalHours}:{value.Minutes:00}:{value.Seconds:00}"
            : $"{value.Minutes}:{value.Seconds:00}";
    }

    private static Button ViewerButton(string icon, string name, double size, bool strong = false)
    {
        var button = new Button
        {
            Content = Icons.Stroke(icon, size >= 44 ? 22 : 18, strong ? Palette.Canvas : ViewerInk),
            Width = size, Height = size, MinWidth = size, MinHeight = size, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(size / 2), HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = strong ? Palette.Primary : OverlaySurface,
            BorderBrush = strong ? Palette.Primary : OverlayBorder, BorderThickness = new Thickness(1)
        };
        if (!strong) button.Classes.Add("icon-btn");
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
        return button;
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        progressTimer.Stop();
        if (session is not IVideoGestureSource) session.ToggleRequested -= OnToggleRequested;
        session.StateChanged -= OnSessionStateChanged;
        if (session is IVideoGestureSource gestures)
        {
            gestures.DragMoved -= OnGestureDragMoved;
            gestures.DragEnded -= OnGestureDragEnded;
            gestures.Tapped -= OnGestureTapped;
        }
        await session.DisposeAsync();
    }
}
