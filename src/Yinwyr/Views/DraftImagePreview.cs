using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.GestureRecognizers;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace Yinwyr.Views;

// Inline photo review for Android drafts. Zoom and paging stay on the same surface
// instead of sending the user through a second full-screen viewer.
internal sealed class DraftImagePreview : UserControl
{
    private readonly WriteableBitmap bitmap;
    private readonly int position, count;
    private readonly bool reduceMotion;
    private readonly Image image;
    private readonly ScrollViewer scroll;
    private readonly TranslateTransform swipeTransform = new();
    private readonly Border peekLayer;
    private readonly TranslateTransform peekOffset = new();
    private readonly HorizontalSwipePager pager;
    private double width, height, scale = 1;
    private double? pinchStart;
    private int zoomGeneration;
    private long lastSwipeAt;
    private bool fit = true;
    private bool disposed;

    internal event Action<int>? SwipeRequested;
    internal event Action? InteractionEnded;
    internal bool IsInteracting => !disposed && pager.IsInteracting;
    internal double ZoomScale => scale;
    internal bool IsFit => fit;
    internal bool IsPeeking => pager.IsPeeking;
    internal double DragOffset => pager.DragOffset;
    internal Control? PeekContent => pager.PeekContent;

    public DraftImagePreview(WriteableBitmap bitmap, int position, int count, bool reduceMotion,
        Func<int, Control?>? peekFactory = null)
    {
        this.bitmap = bitmap;
        this.position = position;
        this.count = count;
        this.reduceMotion = reduceMotion;
        ClipToBounds = true;
        Focusable = true;
        Background = Brushes.Transparent;
        AutomationProperties.SetName(this, "Photo preview");
        AutomationProperties.SetHelpText(this, "Pinch or double-tap to zoom. Swipe sideways to switch attachments.");

        image = new Image
        {
            Source = bitmap,
            Stretch = Stretch.Fill,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        scroll = new ScrollViewer
        {
            Content = image,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Background = Brushes.Transparent,
            IsScrollChainingEnabled = false
        };
        if (!reduceMotion) scroll.RenderTransform = swipeTransform;
        image.GestureRecognizers.Add(new PinchGestureRecognizer());
        image.GestureRecognizers.Add(new ScrollGestureRecognizer { CanHorizontallyScroll = true, CanVerticallyScroll = true });
        image.AddHandler(InputElement.PinchEvent, (_, e) =>
        {
            if (width <= 0 || height <= 0) return;
            zoomGeneration++;
            pinchStart ??= scale;
            Zoom(pinchStart.Value * e.Scale, null);
            e.Handled = true;
        });
        image.AddHandler(InputElement.PinchEndedEvent, (_, _) => pinchStart = null);
        image.AddHandler(InputElement.DoubleTappedEvent, (_, e) =>
        {
            if (width <= 0 || height <= 0) return;
            if (Environment.TickCount64 - lastSwipeAt < 400) return;
            ToggleZoom(e.GetPosition(scroll));
            e.Handled = true;
        });
        scroll.AddHandler(InputElement.PointerWheelChangedEvent, (_, e) =>
        {
            if (width <= 0 || height <= 0 || e.Delta.Y == 0) return;
            zoomGeneration++;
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

        peekLayer = new Border
        {
            IsHitTestVisible = false, IsVisible = false, ClipToBounds = true,
            Background = Palette.Canvas, RenderTransform = peekOffset
        };
        pager = new HorizontalSwipePager(this, peekLayer, swipeTransform, peekOffset,
            position, count,
            () => fit && !pinchStart.HasValue && !disposed,
            null,
            index => peekFactory?.Invoke(index),
            direction => SwipeRequested?.Invoke(direction),
            reduceMotion,
            () => lastSwipeAt = Environment.TickCount64,
            () => InteractionEnded?.Invoke());

        AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key is Key.Add or Key.OemPlus) { ZoomIn(); e.Handled = true; }
            else if (e.Key is Key.Subtract or Key.OemMinus) { ZoomOut(); e.Handled = true; }
            else if (e.Key is Key.D0 or Key.NumPad0) { ResetFit(); e.Handled = true; }
            else if (e.Key is Key.Enter or Key.Space)
            {
                ToggleZoom(new Point(scroll.Bounds.Width / 2, scroll.Bounds.Height / 2));
                e.Handled = true;
            }
            else if (e.Key is Key.Left or Key.Right)
            {
                int direction = e.Key == Key.Right ? 1 : -1;
                if (position + direction < 0 || position + direction >= count) return;
                SwipeRequested?.Invoke(direction);
                e.Handled = true;
            }
        });
        scroll.SizeChanged += (_, _) =>
        {
            if (fit) ApplyFit();
            else SetScale(Math.Clamp(scale, FitScale(), 4));
        };
        AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(ApplyFit, DispatcherPriority.Loaded);
        DetachedFromVisualTree += (_, _) =>
        {
            disposed = true;
            zoomGeneration++;
            pager.Cancel(settle: false);
        };
        Content = new Grid { Children = { peekLayer, scroll } };
    }

    internal void ZoomIn() => Zoom(scale * 1.4, null);
    internal void ZoomOut() => Zoom(scale / 1.4, null);

    internal void ResetFit()
    {
        fit = true;
        ApplyFit();
        scroll.Offset = default;
    }

    private double FitScale()
    {
        var pixels = bitmap.PixelSize;
        if (pixels.Width <= 0 || pixels.Height <= 0) return 1;
        double viewportWidth = Math.Max(1, scroll.Bounds.Width);
        double viewportHeight = Math.Max(1, scroll.Bounds.Height);
        return Math.Min(1, Math.Min(viewportWidth / pixels.Width, viewportHeight / pixels.Height));
    }

    private void ApplyFit()
    {
        var pixels = bitmap.PixelSize;
        width = pixels.Width;
        height = pixels.Height;
        if (width <= 0 || height <= 0) return;
        SetScale(FitScale());
    }

    private void SetScale(double value)
    {
        scale = Math.Max(0.01, value);
        image.Width = width * scale;
        image.Height = height * scale;
    }

    private void ToggleZoom(Point point)
    {
        int generation = ++zoomGeneration;
        double initial = scale;
        double target = fit ? Math.Min(4, FitScale() * 2.5) : FitScale();
        double x = (point.X + scroll.Offset.X - Math.Max(0, scroll.Bounds.Width - image.Width) / 2) / initial;
        double y = (point.Y + scroll.Offset.Y - Math.Max(0, scroll.Bounds.Height - image.Height) / 2) / initial;
        void Apply(double value)
        {
            SetScale(value);
            fit = Math.Abs(value - FitScale()) < 0.001;
            scroll.Offset = fit ? default :
                new Vector(Math.Max(0, x * value - point.X), Math.Max(0, y * value - point.Y));
        }
        if (reduceMotion || TopLevel.GetTopLevel(this) is not { } top)
        {
            Apply(target);
            return;
        }
        TimeSpan? start = null;
        void Frame(TimeSpan now)
        {
            if (generation != zoomGeneration || disposed || TopLevel.GetTopLevel(this) != top) return;
            start ??= now;
            double t = Math.Clamp((now - start.Value).TotalMilliseconds / 200, 0, 1);
            Apply(target + (initial - target) * Math.Pow(1 - t, 3));
            if (t < 1) top.RequestAnimationFrame(Frame);
        }
        top.RequestAnimationFrame(Frame);
    }

    private void Zoom(double requested, Point? focus)
    {
        var pixels = bitmap.PixelSize;
        if (pixels.Width <= 0 || pixels.Height <= 0 || !double.IsFinite(requested)) return;
        double fitScale = FitScale();
        double next = Math.Clamp(requested, fitScale, 4);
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
        scroll.Offset = new Vector(
            Math.Max(0, (offset.X + viewportWidth / 2) * ratio - viewportWidth / 2),
            Math.Max(0, (offset.Y + viewportHeight / 2) * ratio - viewportHeight / 2));
    }

}
