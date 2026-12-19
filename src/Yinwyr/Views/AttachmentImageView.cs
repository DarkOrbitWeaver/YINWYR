using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.GestureRecognizers;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Yinwyr.Controls;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

internal sealed record AttachmentGalleryItem(string EventId, string Name, string? Caption);

internal sealed class AttachmentImageView : UserControl, IDisposable
{
    private static readonly IBrush OverlaySurface = new SolidColorBrush(Color.FromArgb(196, 16, 16, 16));
    private static readonly IBrush OverlayBorder = new SolidColorBrush(Color.FromArgb(74, 255, 255, 255));
    private readonly IReadOnlyList<AttachmentGalleryItem> items;
    private readonly Func<int, IProgress<AttachmentProgress>, CancellationToken, Task<DecodedAttachmentImage?>>? loader;
    private readonly TaskCompletionSource close = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Image image = new()
    {
        IsVisible = false, Stretch = Stretch.Fill,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly ScrollViewer scroll;
    private readonly TextBlock titleText = new()
    {
        FontSize = 13.5, Foreground = Palette.Primary, TextTrimming = TextTrimming.CharacterEllipsis,
        MaxLines = 1, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock counterText = new()
    {
        FontSize = 12.5, Foreground = Palette.Secondary, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock captionText = new()
    {
        FontSize = 13.5, LineHeight = 19, Foreground = Palette.Primary,
        TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center
    };
    private readonly Border captionBar;
    private readonly StackPanel loadingPanel;
    private readonly TextBlock loadingText = new()
    {
        FontSize = 13, Foreground = Palette.Secondary, HorizontalAlignment = HorizontalAlignment.Center,
        TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 320
    };
    private readonly ProgressBar loadingBar = new()
    {
        IsIndeterminate = true, Height = 2, Width = 110, Margin = new Thickness(0, 8, 0, 0)
    };
    private readonly Button previousButton, nextButton, zoomOutButton, zoomInButton, fitButton, closeButton, retryButton;
    private readonly Border zoomBar;
    private WriteableBitmap? bitmap;
    private CancellationTokenSource? loadCancellation;
    private double scale = 1;
    private double? pinchStart;
    private bool fit = true;
    private int index, width, height;
    private bool disposed;

    public AttachmentImageView(string name, DecodedAttachmentImage decoded)
        : this([new AttachmentGalleryItem("", name, null)], 0, null, decoded) { }

    public AttachmentImageView(IReadOnlyList<AttachmentGalleryItem> galleryItems, int startIndex,
        Func<int, CancellationToken, Task<DecodedAttachmentImage?>> load)
        : this(galleryItems, startIndex, (index, _, ct) => load(index, ct), null) { }

    internal AttachmentImageView(IReadOnlyList<AttachmentGalleryItem> galleryItems, int startIndex,
        Func<int, IProgress<AttachmentProgress>, CancellationToken, Task<DecodedAttachmentImage?>> load)
        : this(galleryItems, startIndex, load, null) { }

    private AttachmentImageView(IReadOnlyList<AttachmentGalleryItem> galleryItems, int startIndex,
        Func<int, IProgress<AttachmentProgress>, CancellationToken, Task<DecodedAttachmentImage?>>? load,
        DecodedAttachmentImage? initial)
    {
        if (galleryItems.Count == 0) throw new ArgumentException("Expected at least one image.", nameof(galleryItems));
        items = galleryItems;
        loader = load;
        index = Math.Clamp(startIndex, 0, items.Count - 1);
        Background = Palette.Canvas;
        Focusable = true;
        ClipToBounds = true;
        AutomationProperties.SetName(this, items.Count > 1 ? "Photo gallery" : "Photo viewer");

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
        image.GestureRecognizers.Add(new PinchGestureRecognizer());
        image.GestureRecognizers.Add(new ScrollGestureRecognizer { CanHorizontallyScroll = true, CanVerticallyScroll = true });
        image.AddHandler(InputElement.PinchEvent, (_, e) =>
        {
            if (width <= 0 || height <= 0) return;
            pinchStart ??= scale;
            Zoom(pinchStart.Value * e.Scale, null);
            e.Handled = true;
        });
        image.AddHandler(InputElement.PinchEndedEvent, (_, _) => pinchStart = null);
        image.AddHandler(InputElement.DoubleTappedEvent, (_, e) =>
        {
            if (width <= 0 || height <= 0) return;
            if (fit) Zoom(FitScale() * 2.5, null);
            else { fit = true; ApplyFit(); scroll.Offset = default; }
            e.Handled = true;
        });
        scroll.AddHandler(InputElement.PointerWheelChangedEvent, (_, e) =>
        {
            if (width <= 0 || height <= 0 || e.Delta.Y == 0) return;
            Zoom(scale * (e.Delta.Y > 0 ? 1.16 : 1 / 1.16), e.GetPosition(scroll));
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);

        IPointer? panPointer = null;
        Point panStart = default;
        Vector panOrigin = default;
        image.PointerPressed += (_, e) =>
        {
            if (e.Pointer.Type != PointerType.Mouse || scale <= FitScale() + 0.01 ||
                !e.GetCurrentPoint(image).Properties.IsLeftButtonPressed) return;
            panPointer = e.Pointer;
            panStart = e.GetPosition(scroll);
            panOrigin = scroll.Offset;
            e.Pointer.Capture(image);
        };
        image.PointerMoved += (_, e) =>
        {
            if (panPointer != e.Pointer) return;
            var delta = e.GetPosition(scroll) - panStart;
            scroll.Offset = new Vector(Math.Max(0, panOrigin.X - delta.X), Math.Max(0, panOrigin.Y - delta.Y));
            e.Handled = true;
        };
        image.PointerReleased += (_, e) =>
        {
            if (panPointer != e.Pointer) return;
            panPointer = null;
            e.Pointer.Capture(null);
        };
        image.PointerCaptureLost += (_, _) => panPointer = null;

        IPointer? swipePointer = null;
        Point swipeStart = default;
        bool swipeReady = false;
        scroll.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (e.Pointer.Type != PointerType.Touch || items.Count <= 1 || !fit || width <= 0) return;
            if (swipePointer is not null) { swipePointer = null; swipeReady = false; return; }
            swipePointer = e.Pointer;
            swipeStart = e.GetPosition(this);
            swipeReady = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        scroll.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            if (swipePointer != e.Pointer || !swipeReady) return;
            var delta = e.GetPosition(this) - swipeStart;
            if (Math.Abs(delta.Y) > 14 && Math.Abs(delta.Y) > Math.Abs(delta.X))
            {
                swipePointer = null;
                swipeReady = false;
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        scroll.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (swipePointer != e.Pointer) return;
            var delta = e.GetPosition(this) - swipeStart;
            bool go = swipeReady && Math.Abs(delta.X) >= 56 && Math.Abs(delta.X) >= Math.Abs(delta.Y) * 1.5;
            swipePointer = null;
            swipeReady = false;
            if (!go) return;
            e.Handled = true;
            _ = NavigateAsync(delta.X < 0 ? 1 : -1);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        scroll.PointerCaptureLost += (_, _) => { swipePointer = null; swipeReady = false; };
        scroll.SizeChanged += (_, _) => { if (fit) ApplyFit(); };

        closeButton = RoundButton(Icons.Close, "Close", () => close.TrySetResult());
        previousButton = RoundButton(Icons.ChevronLeft, "Previous photo", () => _ = NavigateAsync(-1), 44);
        previousButton.HorizontalAlignment = HorizontalAlignment.Left;
        previousButton.VerticalAlignment = VerticalAlignment.Center;
        previousButton.Margin = new Thickness(12, 0, 0, 0);
        nextButton = RoundButton(Icons.ChevronRight, "Next photo", () => _ = NavigateAsync(1), 44);
        nextButton.HorizontalAlignment = HorizontalAlignment.Right;
        nextButton.VerticalAlignment = VerticalAlignment.Center;
        nextButton.Margin = new Thickness(0, 0, 12, 0);
        zoomOutButton = RoundButton(Icons.ZoomOut, "Zoom out", () => Zoom(scale / 1.4, null), 36);
        fitButton = RoundButton(Icons.Fit, "Fit", () =>
        {
            fit = true;
            ApplyFit();
            scroll.Offset = default;
        }, 36);
        zoomInButton = RoundButton(Icons.ZoomIn, "Zoom in", () => Zoom(scale * 1.4, null), 36);
        retryButton = new Button
        {
            Content = "Retry",
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 10, 0, 0)
        };
        retryButton.Classes.Add("secondary");
        AutomationProperties.SetName(retryButton, "Retry photo");
        retryButton.Click += (_, _) => _ = LoadCurrentAsync();

        var separator = new TextBlock
        {
            Text = "·", FontSize = 12.5, Foreground = Palette.Secondary, VerticalAlignment = VerticalAlignment.Center,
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
        var spacer = new Border { Width = 40 };
        var topBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10,
            Margin = new Thickness(14, 12, 14, 0), VerticalAlignment = VerticalAlignment.Top,
            Children = { closeButton, titlePill, spacer }
        };
        Grid.SetColumn(titlePill, 1);
        Grid.SetColumn(spacer, 2);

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
        loadingPanel = new StackPanel
        {
            IsVisible = false, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Children = { loadingBar, loadingText, retryButton }
        };

        var layout = new Grid();
        layout.Children.Add(scroll);
        layout.Children.Add(captionBar);
        layout.Children.Add(loadingPanel);
        layout.Children.Add(topBar);
        layout.Children.Add(previousButton);
        layout.Children.Add(nextButton);
        layout.Children.Add(zoomBar);
        Content = layout;

        AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { close.TrySetResult(); e.Handled = true; }
            else if (e.Key == Key.Left && items.Count > 1) { _ = NavigateAsync(-1); e.Handled = true; }
            else if (e.Key == Key.Right && items.Count > 1) { _ = NavigateAsync(1); e.Handled = true; }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AttachedToVisualTree += (_, _) =>
        {
            if (width > 0 && fit) ApplyFit();
            Dispatcher.UIThread.Post(() => Focus());
        };

        UpdateHeader();
        if (initial is not null)
        {
            ShowDecoded(initial);
        }
        else if (loader is not null)
        {
            _ = LoadCurrentAsync();
        }
    }

    private static Button RoundButton(string icon, string name, Action action, double size = 40)
    {
        var button = new Button
        {
            Content = Icons.Stroke(icon, size >= 44 ? 21 : 18, Palette.Primary),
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

    private void UpdateHeader()
    {
        var item = items[index];
        titleText.Text = item.Name;
        counterText.Text = $"{index + 1} of {items.Count}";
        counterText.IsVisible = items.Count > 1;
        captionText.Text = item.Caption ?? "";
        captionBar.IsVisible = !string.IsNullOrWhiteSpace(item.Caption);
        previousButton.IsVisible = items.Count > 1;
        nextButton.IsVisible = items.Count > 1;
        previousButton.IsEnabled = index > 0;
        nextButton.IsEnabled = index + 1 < items.Count;
    }

    private void ShowDecoded(DecodedAttachmentImage decoded)
    {
        var next = AttachmentBitmap.Create(decoded);
        ReplaceBitmap(next, decoded.Width, decoded.Height);
        loadingPanel.IsVisible = false;
        image.IsVisible = true;
        zoomBar.IsVisible = true;
        fit = true;
        ApplyFit();
    }

    private async Task LoadCurrentAsync()
    {
        if (loader is null || disposed) return;
        loadCancellation?.Cancel();
        loadCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        loadCancellation = cancellation;
        UpdateHeader();
        loadingText.Text = "Loading photo…";
        loadingBar.IsIndeterminate = true;
        loadingBar.Minimum = 0;
        loadingBar.Maximum = 1;
        loadingBar.Value = 0;
        loadingBar.IsVisible = true;
        loadingPanel.IsVisible = true;
        retryButton.IsVisible = false;
        image.IsVisible = false;
        zoomBar.IsVisible = false;
        try
        {
            var progress = new Progress<AttachmentProgress>(update =>
            {
                if (token.IsCancellationRequested || disposed) return;
                UpdateLoadingProgress(update);
            });
            var decoded = await loader(index, progress, token);
            if (token.IsCancellationRequested || disposed)
            {
                decoded?.Dispose();
                return;
            }
            if (decoded is null)
            {
                ShowError("This photo couldn't be loaded.");
                return;
            }
            using (decoded)
            {
                var next = AttachmentBitmap.Create(decoded);
                if (token.IsCancellationRequested || disposed)
                {
                    AttachmentBitmap.ClearAndDispose(next);
                    return;
                }
                ReplaceBitmap(next, decoded.Width, decoded.Height);
            }
            loadingPanel.IsVisible = false;
            image.IsVisible = true;
            zoomBar.IsVisible = true;
            fit = true;
            scroll.Offset = default;
            ApplyFit();
            Focus();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidDataException or System.Security.Cryptography.CryptographicException or
            Microsoft.Data.Sqlite.SqliteException)
        {
            if (!token.IsCancellationRequested && !disposed)
                ShowError("This photo couldn't be opened. It may be damaged or in an unsupported format.");
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or IOException or InvalidOperationException or
            OperationCanceledException or TimeoutException)
        {
            if (!token.IsCancellationRequested && !disposed)
                ShowError("Couldn't download this photo. Check your connection and try again.");
        }
        finally
        {
            if (ReferenceEquals(loadCancellation, cancellation))
            {
                loadCancellation = null;
                cancellation.Dispose();
            }
        }
    }

    private void UpdateLoadingProgress(AttachmentProgress progress)
    {
        if (progress.Phase != AttachmentPhase.Downloading || progress.TotalBytes <= 0) return;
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
        loadingText.Text = message;
        loadingBar.IsVisible = false;
        loadingPanel.IsVisible = true;
        retryButton.IsVisible = true;
        image.IsVisible = false;
        zoomBar.IsVisible = false;
    }

    private async Task NavigateAsync(int delta)
    {
        int next = index + delta;
        if (next < 0 || next >= items.Count || loader is null) return;
        index = next;
        await LoadCurrentAsync();
    }

    private double FitScale()
    {
        if (width <= 0 || height <= 0) return 1;
        double viewportWidth = Math.Max(1, scroll.Bounds.Width);
        double viewportHeight = Math.Max(1, scroll.Bounds.Height);
        return Math.Min(1, Math.Min(viewportWidth / width, viewportHeight / height));
    }

    private void ApplyFit()
    {
        if (width <= 0 || height <= 0) return;
        SetScale(FitScale());
    }

    private void SetScale(double value)
    {
        scale = Math.Max(0.01, value);
        image.Width = width * scale;
        image.Height = height * scale;
    }

    private void Zoom(double requested, Point? focus)
    {
        if (width <= 0 || height <= 0 || !double.IsFinite(requested)) return;
        double fitScale = FitScale();
        double next = Math.Clamp(requested, Math.Min(fitScale, 4), 4);
        fit = Math.Abs(next - fitScale) < 0.001;
        double ratio = next / Math.Max(0.01, scale);
        double viewportWidth = Math.Max(1, scroll.Bounds.Width);
        double viewportHeight = Math.Max(1, scroll.Bounds.Height);
        if (focus is { } point && next > fitScale + 0.001)
        {
            double contentX = (scroll.Offset.X + point.X) * ratio;
            double contentY = (scroll.Offset.Y + point.Y) * ratio;
            SetScale(next);
            scroll.Offset = new Vector(Math.Max(0, contentX - point.X), Math.Max(0, contentY - point.Y));
            return;
        }
        var offset = scroll.Offset;
        SetScale(next);
        if (fit)
        {
            scroll.Offset = default;
            return;
        }
        scroll.Offset = new Vector(Math.Max(0, (offset.X + viewportWidth / 2) * ratio - viewportWidth / 2),
            Math.Max(0, (offset.Y + viewportHeight / 2) * ratio - viewportHeight / 2));
    }

    private void ReplaceBitmap(WriteableBitmap next, int sourceWidth, int sourceHeight)
    {
        var previous = bitmap;
        bitmap = next;
        width = sourceWidth;
        height = sourceHeight;
        image.Source = bitmap;
        if (previous is not null) AttachmentBitmap.ClearAndDispose(previous);
    }

    public Task WaitForCloseAsync(CancellationToken ct) => close.Task.WaitAsync(ct);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        loadCancellation?.Cancel();
        loadCancellation?.Dispose();
        loadCancellation = null;
        image.Source = null;
        if (bitmap is not null)
        {
            AttachmentBitmap.ClearAndDispose(bitmap);
            bitmap = null;
        }
        close.TrySetResult();
    }
}
