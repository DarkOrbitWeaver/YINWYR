using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace Yinwyr.Views;

internal static class ViewMotion
{
    public static async Task EnterAsync(Control view, TimeSpan duration, double x = 0, double y = 0,
        double initialOpacity = 0, CancellationToken cancellation = default)
    {
        if (duration == TimeSpan.Zero || cancellation.IsCancellationRequested) return;

        TranslateTransform? offset = null;
        try
        {
            var fade = Create(duration, Visual.OpacityProperty, initialOpacity, 1d);
            if (x == 0 && y == 0)
            {
                await fade.RunAsync(view, cancellation);
                return;
            }
            offset = new TranslateTransform(x, y);
            view.RenderTransform = offset;
            Task fading = fade.RunAsync(view, cancellation);
            // Transform properties use transitions on the transform itself. Keyframe
            // transform animations target the visual that owns the transform.
            offset.Transitions = new Transitions
            {
                new DoubleTransition { Property = TranslateTransform.XProperty, Duration = duration, Easing = new CubicEaseInOut() },
                new DoubleTransition { Property = TranslateTransform.YProperty, Duration = duration, Easing = new CubicEaseInOut() }
            };
            await Task.Delay(16, cancellation);
            offset.X = offset.Y = 0;
            await fading;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            if (offset is not null && ReferenceEquals(view.RenderTransform, offset)) view.RenderTransform = null;
        }
    }

    private static Animation Create(TimeSpan duration, AvaloniaProperty property, double from, double to) => new()
    {
        Duration = duration,
        Easing = new CubicEaseOut(),
        Children =
        {
            new KeyFrame { Cue = new Cue(0), Setters = { new Setter(property, from) } },
            new KeyFrame { Cue = new Cue(1), Setters = { new Setter(property, to) } }
        }
    };
}
