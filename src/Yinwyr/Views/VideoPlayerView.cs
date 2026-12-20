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
    private readonly AspectRatioPanel stage = new() { AspectRatio = 16d / 9d };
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
    private readonly Border seekTrack = new()
    {
        Height = 22, Background = Brushes.Transparent, Focusable = true,
        Cursor = new Cursor(StandardCursorType.Hand)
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
        Width = 12, Height = 12, CornerRadius = new CornerRadius(6), Background = ViewerInk,
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false, IsVisible = false
    };
    private readonly TranslateTransform seekThumbOffset = new();
    private readonly TextBlock timeText = new()
    {
        Text = "0:00 / 0:00", FontSize = 12, Foreground = ViewerMuted, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly DispatcherTimer progressTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly TaskCompletionSource close = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IPointer? seekPointer;
    private bool draggingSeek;
    private bool closeRequested;
    private bool playWhenReady;
    private bool disposed;
    private string? playbackError;
    private double displayedRatio;

    public VideoPlayerView(string name, IVideoPlaybackHost host, byte[] bytes, CancellationToken ct, bool playOnOpen)
    {
        playWhenReady = playOnOpen;
        session = host.Open(bytes, name, ct);
        Background = Palette.Canvas;
        Focusable = true;
        ClipToBounds = true;
        AutomationProperties.SetName(this, "Video player");

        stage.Children.Add(session.View);
        var stageFrame = new Border
        {
            Background = Palette.Canvas, ClipToBounds = true,
            Margin = new Thickness(0, 58, 0, 68), Child = stage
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

        session.ToggleRequested += OnToggleRequested;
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

        DockPanel.SetDock(timeText, Dock.Right);
        timeText.Margin = new Thickness(12, 0, 0, 0);
        var transport = new Border
        {
            Background = OverlaySurface, BorderBrush = OverlayBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16), Padding = new Thickness(12, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(16, 0, 16, 18),
            Child = new DockPanel { Children = { timeText, seekTrack } }
        };

        var layout = new Grid();
        layout.Children.Add(stageFrame);
        layout.Children.Add(loadingPanel);
        layout.Children.Add(topBar);
        layout.Children.Add(transport);
        Content = layout;

        AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { RequestClose(); e.Handled = true; }
            else if (e.Key == Key.Space) { _ = TogglePlaybackAsync(); e.Handled = true; }
            else if (e.Key is Key.Left or Key.Right && CanSeek())
            {
                double delta = e.Key == Key.Left ? -5 : 5;
                double target = Math.Clamp(session.Position.TotalSeconds + delta, 0, session.Duration.TotalSeconds);
                _ = SeekToAsync(TimeSpan.FromSeconds(target));
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);

        progressTimer.Tick += (_, _) =>
        {
            if (!disposed && !draggingSeek && session.IsReady) UpdateProgress(session.Position);
        };
        session.StateChanged += OnSessionStateChanged;
        AttachedToVisualTree += (_, _) =>
        {
            Dispatcher.UIThread.Post(() => Focus());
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
            _ = TogglePlaybackAsync();
            return;
        }
        progressTimer.IsEnabled = ready && session.IsPlaying && !closeRequested;
        session.View.IsVisible = error is null;
        if (ready)
        {
            seekThumb.IsVisible = true;
            UpdateProgress(draggingSeek ? TimeSpan.FromSeconds(displayedRatio * session.Duration.TotalSeconds) : session.Position);
        }
        else
        {
            seekThumb.IsVisible = false;
            timeText.Text = "0:00";
        }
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
        timeText.Text = $"{FormatTime(TimeSpan.FromSeconds(elapsed))} / {FormatTime(session.Duration)}";
    }

    private void UpdateSeekVisual(double ratio)
    {
        double width = seekTrack.Bounds.Width;
        if (width <= 0) return;
        ratio = Math.Clamp(ratio, 0, 1);
        seekFill.Width = width * ratio;
        seekThumbOffset.X = Math.Clamp(width * ratio - 6, 0, Math.Max(0, width - 12));
    }

    private void OnToggleRequested() => _ = TogglePlaybackAsync();

    private async Task TogglePlaybackAsync()
    {
        if (!session.IsReady || (session.Error ?? playbackError) is not null) return;
        try
        {
            if (session.IsPlaying) session.Pause();
            else await session.PlayAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or ObjectDisposedException)
        {
            playbackError = "This video couldn't be played.";
        }
        UpdateState();
    }

    private async Task SeekToAsync(TimeSpan position)
    {
        if (!CanSeek()) return;
        try { await session.SeekAsync(position); }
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
            Content = Icons.Stroke(icon, size >= 44 ? 21 : 18, ViewerInk),
            Width = size, Height = size, MinWidth = size, MinHeight = size, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(size / 2), HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = strong ? Palette.Primary : OverlaySurface,
            BorderBrush = strong ? Palette.Primary : OverlayBorder, BorderThickness = new Thickness(1)
        };
        if (strong)
        {
            button.Content = Icons.Stroke(icon, size >= 44 ? 21 : 18, Palette.Canvas);
        }
        else button.Classes.Add("icon-btn");
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
        return button;
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        progressTimer.Stop();
        session.ToggleRequested -= OnToggleRequested;
        session.StateChanged -= OnSessionStateChanged;
        await session.DisposeAsync();
    }
}
