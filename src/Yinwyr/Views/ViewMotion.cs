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
