using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.GestureRecognizers;
using Avalonia.Media;
using Avalonia.Styling;

namespace Yinwyr.Views;

internal static class ViewMotion
{
    // Touch panning for a zoomed photo. Avalonia 12.2.1 ends a two-axis glide as soon as either
    // axis is slow, which stops a straight flick at once, so only the faster axis may end it.
    public static void AddPhotoPan(Control photo)
    {
        var pan = new ScrollGestureRecognizer
        {
            CanHorizontallyScroll = true, CanVerticallyScroll = true, IsScrollInertiaEnabled = true
        };
        photo.GestureRecognizers.Add(pan);
        photo.AddHandler(InputElement.ScrollGestureInertiaStartingEvent, (_, e) =>
        {
            pan.CanVerticallyScroll = Math.Abs(e.Inertia.Y) >= Math.Abs(e.Inertia.X);
            pan.CanHorizontallyScroll = !pan.CanVerticallyScroll;
        });
        photo.AddHandler(InputElement.ScrollGestureEndedEvent,
            (_, _) => pan.CanHorizontallyScroll = pan.CanVerticallyScroll = true);
    }

    public static async Task EnterAsync(Control view, TimeSpan duration, double x = 0, double y = 0,
        double initialOpacity = 0, CancellationToken cancellation = default)
    {
        if (duration == TimeSpan.Zero || cancellation.IsCancellationRequested) return;

        TranslateTransform? offset = null;
        try
        {
            var start = new KeyFrame { Cue = new Cue(0) };
            var end = new KeyFrame { Cue = new Cue(1) };
            if (x != 0 || y != 0)
            {
                offset = new TranslateTransform();
                view.RenderTransform = offset;
                if (x != 0)
                {
                    start.Setters.Add(new Setter(TranslateTransform.XProperty, x));
                    end.Setters.Add(new Setter(TranslateTransform.XProperty, 0d));
                }
                if (y != 0)
                {
                    start.Setters.Add(new Setter(TranslateTransform.YProperty, y));
                    end.Setters.Add(new Setter(TranslateTransform.YProperty, 0d));
                }
            }
            if (initialOpacity != 1)
            {
                start.Setters.Add(new Setter(Visual.OpacityProperty, initialOpacity));
                end.Setters.Add(new Setter(Visual.OpacityProperty, 1d));
            }
            if (start.Setters.Count == 0) return;

            // Avalonia resolves transform setters through the visual that owns the transform.
            var animation = new Animation
            {
                Duration = duration,
                Easing = new CubicEaseOut(),
                Children = { start, end }
            };
            await animation.RunAsync(view, cancellation);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            if (offset is not null && ReferenceEquals(view.RenderTransform, offset)) view.RenderTransform = null;
        }
    }
}
