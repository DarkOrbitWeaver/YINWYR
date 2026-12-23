using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;

namespace Yinwyr.Views;

// Zoom and panning of the photo inside a scroll viewer: pinch, double tap, mouse wheel and
// mouse drag. A photo smaller than the viewport stays centred.
internal sealed class PhotoZoom
{
    private const double MaxScale = 4;
    private const double ButtonStep = 1.4;
    private const double WheelStep = 1.16;
    private readonly ScrollViewer scroll;
    private readonly Image image;
    private readonly bool reduceMotion;
    private int width, height;
    private double? pinchStart;
    private Size lastViewport;
    private int generation;

    public PhotoZoom(ScrollViewer scroll, Image image, bool reduceMotion, Func<bool> acceptsDoubleTap)
    {
        this.scroll = scroll;
        this.image = image;
        this.reduceMotion = reduceMotion;
        image.GestureRecognizers.Add(new PinchGestureRecognizer());
        ViewMotion.AddPhotoPan(image);
        image.AddHandler(InputElement.PinchEvent, (_, e) =>
        {
            if (!HasPhoto) return;
            Pinched?.Invoke();
            pinchStart ??= Scale;
            ZoomTo(pinchStart.Value * e.Scale);
            e.Handled = true;
        });
        image.AddHandler(InputElement.PinchEndedEvent, (_, _) => pinchStart = null);
        image.AddHandler(InputElement.DoubleTappedEvent, (_, e) =>
        {
            if (!HasPhoto || !acceptsDoubleTap()) return;
            DoubleTapped?.Invoke();
            Toggle(e.GetPosition(scroll));
            e.Handled = true;
        });
        scroll.AddHandler(InputElement.PointerWheelChangedEvent, (_, e) =>
        {
            if (!HasPhoto || e.Delta.Y == 0) return;
            ZoomTo(Scale * (e.Delta.Y > 0 ? WheelStep : 1 / WheelStep), e.GetPosition(scroll));
            e.Handled = true;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        scroll.SizeChanged += (_, _) => KeepFraming();
        AttachMousePan();
    }

    public double Scale { get; private set; } = 1;
    public bool IsFit { get; private set; } = true;
    public bool IsPinching => pinchStart.HasValue;
    public event Action? Pinched;
    public event Action? DoubleTapped;

    private bool HasPhoto => width > 0 && height > 0;

    public void Show(Bitmap photo)
    {
        image.Source = photo;
        width = photo.PixelSize.Width;
        height = photo.PixelSize.Height;
        Fit();
    }

    public void Fit()
    {
        generation++;
        IsFit = true;
        if (HasPhoto) SetScale(FitScale(scroll.Bounds.Size));
        scroll.Offset = default;
    }

    public void ZoomIn() => ZoomTo(Scale * ButtonStep);
    public void ZoomOut() => ZoomTo(Scale / ButtonStep);
    public void Toggle() => Toggle(Centre(scroll.Bounds.Size));

    public void StopAnimation() => generation++;

    private void Toggle(Point at)
    {
        int current = ++generation;
        Size viewport = scroll.Bounds.Size;
        double fitted = FitScale(viewport);
        double initial = Scale;
        double target = IsFit ? Math.Min(MaxScale, fitted * 2.5) : fitted;
        Point subject = PhotoPointAt(at, viewport);
        if (reduceMotion || TopLevel.GetTopLevel(scroll) is not { } top)
        {
            Place(target, subject, at);
            return;
        }
        TimeSpan? start = null;
        void Frame(TimeSpan now)
        {
            if (current != generation || TopLevel.GetTopLevel(scroll) != top) return;
            start ??= now;
            double t = Math.Clamp((now - start.Value).TotalMilliseconds / 220, 0, 1);
            Place(target + (initial - target) * Math.Pow(1 - t, 3), subject, at);
            if (t < 1) top.RequestAnimationFrame(Frame);
        }
        top.RequestAnimationFrame(Frame);
    }

    private void ZoomTo(double requested, Point? focus = null)
    {
        if (!HasPhoto || !double.IsFinite(requested)) return;
        generation++;
        Size viewport = scroll.Bounds.Size;
        Point at = focus ?? Centre(viewport);
        Place(Math.Clamp(requested, FitScale(viewport), MaxScale), PhotoPointAt(at, viewport), at);
    }

    // A resize keeps the zoom relative to the fitted size and the point in the middle, so the
    // framing survives rotation, split screen and window drags. A double tap still animating
    // aims at the old viewport, so it stops; a pinch in progress sends its whole factor again,
    // so its start is moved by the same ratio.
    private void KeepFraming()
    {
        Size previous = lastViewport;
        Size viewport = lastViewport = scroll.Bounds.Size;
        if (!HasPhoto || !scroll.IsVisible || viewport.Width <= 0 || viewport.Height <= 0) return;
        if (previous.Width <= 0 || previous.Height <= 0)
        {
            Fit();
            return;
        }
        generation++;
        Point subject = PhotoPointAt(Centre(previous), previous);
        double fitted = FitScale(viewport);
        double target = Math.Clamp(fitted * Math.Max(1, Scale / FitScale(previous)), fitted, MaxScale);
        if (pinchStart is { } started) pinchStart = started * (target / Scale);
        Place(target, new Point(Math.Clamp(subject.X, 0, width), Math.Clamp(subject.Y, 0, height)), Centre(viewport));
    }

    private void Place(double value, Point subject, Point at)
    {
        Size viewport = scroll.Bounds.Size;
        SetScale(value);
        IsFit = Math.Abs(value - FitScale(viewport)) < 0.001;
        // The scroll viewer cuts an offset to the content size it measured last.
        scroll.UpdateLayout();
        scroll.Offset = IsFit ? default : new Vector(
            Math.Max(0, subject.X * value + Margin(viewport.Width, width * value) - at.X),
            Math.Max(0, subject.Y * value + Margin(viewport.Height, height * value) - at.Y));
    }

    private void SetScale(double value)
    {
        Scale = Math.Max(0.01, value);
        image.Width = width * Scale;
        image.Height = height * Scale;
    }

    private Point PhotoPointAt(Point at, Size viewport) => new(
        (scroll.Offset.X + at.X - Margin(viewport.Width, width * Scale)) / Scale,
        (scroll.Offset.Y + at.Y - Margin(viewport.Height, height * Scale)) / Scale);

    private double FitScale(Size viewport) => HasPhoto
        ? Math.Min(1, Math.Min(Math.Max(1, viewport.Width) / width, Math.Max(1, viewport.Height) / height))
        : 1;

    private static double Margin(double viewport, double photo) => Math.Max(0, viewport - photo) / 2;
    private static Point Centre(Size size) => new(size.Width / 2, size.Height / 2);

    private void AttachMousePan()
    {
        IPointer? pointer = null;
        Point start = default;
        Vector origin = default;
        image.PointerPressed += (_, e) =>
        {
            if (IsFit || e.Pointer.Type != PointerType.Mouse || !e.GetCurrentPoint(image).Properties.IsLeftButtonPressed) return;
            pointer = e.Pointer;
            start = e.GetPosition(scroll);
            origin = scroll.Offset;
            e.Pointer.Capture(image);
        };
        image.PointerMoved += (_, e) =>
        {
            if (pointer != e.Pointer) return;
            Vector moved = e.GetPosition(scroll) - start;
            scroll.Offset = new Vector(Math.Max(0, origin.X - moved.X), Math.Max(0, origin.Y - moved.Y));
            e.Handled = true;
        };
        image.PointerReleased += (_, e) =>
        {
            if (pointer != e.Pointer) return;
            pointer = null;
            e.Pointer.Capture(null);
        };
        image.PointerCaptureLost += (_, _) => pointer = null;
    }
}
