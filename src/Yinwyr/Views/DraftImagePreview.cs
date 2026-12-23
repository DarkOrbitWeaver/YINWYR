using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Yinwyr.Views;

// Inline photo review for Android drafts. Zoom and paging stay on the same surface
// instead of sending the user through a second full-screen viewer.
internal sealed class DraftImagePreview : UserControl
{
    private readonly TranslateTransform swipeTransform = new();
    private readonly Border peekLayer;
    private readonly TranslateTransform peekOffset = new();
    private readonly HorizontalSwipePager pager;
    private readonly PhotoZoom zoom;
    private long lastSwipeAt;
    private bool disposed;

    internal event Action<int>? SwipeRequested;
    internal event Action? InteractionEnded;
    internal bool IsInteracting => !disposed && pager.IsInteracting;
    internal double ZoomScale => zoom.Scale;
    internal bool IsFit => zoom.IsFit;
    internal bool IsPeeking => pager.IsPeeking;
    internal double DragOffset => pager.DragOffset;
    internal Control? PeekContent => pager.PeekContent;

    public DraftImagePreview(WriteableBitmap bitmap, int position, int count, bool reduceMotion,
        Func<int, Control?>? peekFactory = null)
    {
        ClipToBounds = true;
        Focusable = true;
        Background = Brushes.Transparent;
        AutomationProperties.SetName(this, "Photo preview");
        AutomationProperties.SetHelpText(this, "Pinch or double-tap to zoom. Swipe sideways to switch attachments.");

        var image = new Image
        {
            Stretch = Stretch.Fill,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        var scroll = new ScrollViewer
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
        zoom = new PhotoZoom(scroll, image, reduceMotion, () => Environment.TickCount64 - lastSwipeAt >= 400);

        peekLayer = new Border
        {
            IsHitTestVisible = false, IsVisible = false, ClipToBounds = true,
            Background = Palette.Canvas, RenderTransform = peekOffset
        };
        pager = new HorizontalSwipePager(this, peekLayer, swipeTransform, peekOffset,
            position, count,
            () => zoom.IsFit && !zoom.IsPinching && !disposed,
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
                zoom.Toggle();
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
        DetachedFromVisualTree += (_, _) =>
        {
            disposed = true;
            zoom.StopAnimation();
            pager.Cancel(settle: false);
        };
        Content = new Grid { Children = { peekLayer, scroll } };
        zoom.Show(bitmap);
    }

    internal void ZoomIn() => zoom.ZoomIn();
    internal void ZoomOut() => zoom.ZoomOut();
    internal void ResetFit() => zoom.Fit();
}
