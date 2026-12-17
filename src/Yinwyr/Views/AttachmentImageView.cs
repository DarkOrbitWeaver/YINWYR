using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.GestureRecognizers;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Yinwyr.Views;

internal sealed class AttachmentImageView : UserControl, IDisposable
{
    private readonly WriteableBitmap bitmap;
    private readonly Image image;
    private readonly ScrollViewer scroll;
    private readonly int width, height;
    private readonly TaskCompletionSource close = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private double scale = 1;
    private double? pinchStart;
    private bool fit = true;

    public AttachmentImageView(string name, DecodedAttachmentImage decoded)
    {
        width = decoded.Width;
        height = decoded.Height;
        bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        try
        {
            using var frame = bitmap.Lock();
            for (int y = 0; y < height; y++)
                Marshal.Copy(decoded.Pixels, y * width * 4, IntPtr.Add(frame.Address, y * frame.RowBytes), width * 4);
        }
        catch { bitmap.Dispose(); throw; }
        image = new Image { Source = bitmap, Stretch = Stretch.Fill, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center };
        scroll = new ScrollViewer
        {
            Content = image, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
        };
        image.GestureRecognizers.Add(new PinchGestureRecognizer());
        image.GestureRecognizers.Add(new ScrollGestureRecognizer { CanHorizontallyScroll = true, CanVerticallyScroll = true });
        image.AddHandler(InputElement.PinchEvent, (_, e) =>
        {
            pinchStart ??= scale;
            Zoom(pinchStart.Value * e.Scale);
            e.Handled = true;
        });
        image.AddHandler(InputElement.PinchEndedEvent, (_, _) => pinchStart = null);
        scroll.SizeChanged += (_, _) => { if (fit) ApplyFit(); };

        var title = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center, FontSize = 16 };
        var closeButton = new Button { Content = "Close" };
        closeButton.Classes.Add("secondary");
        closeButton.Click += (_, _) => close.TrySetResult();
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        header.Children.Add(title);
        Grid.SetColumn(closeButton, 1);
        header.Children.Add(closeButton);
        var fitButton = ZoomButton("Fit", () => { fit = true; ApplyFit(); scroll.Offset = default; });
        var minus = ZoomButton("Zoom out", () => Zoom(scale / 1.4));
        var plus = ZoomButton("Zoom in", () => Zoom(scale * 1.4));
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center, Children = { minus, fitButton, plus } };
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 12, Margin = new Thickness(16) };
        layout.Children.Add(header);
        Grid.SetRow(scroll, 1);
        layout.Children.Add(scroll);
        Grid.SetRow(controls, 2);
        layout.Children.Add(controls);
        Content = layout;
    }

    private static Button ZoomButton(string label, Action action)
    {
        var button = new Button { Content = label, MinHeight = 44 };
        button.Classes.Add("secondary");
        button.Click += (_, _) => action();
        return button;
    }

    private double FitScale() => Math.Min(1, Math.Min(Math.Max(1, scroll.Bounds.Width) / width,
        Math.Max(1, scroll.Bounds.Height) / height));

    private void ApplyFit() => SetScale(FitScale());

    private void Zoom(double requested)
    {
        if (!double.IsFinite(requested)) return;
        fit = false;
        double next = Math.Clamp(requested, Math.Min(FitScale(), 4), 4);
        var offset = scroll.Offset;
        var viewport = scroll.Viewport;
        double ratio = next / scale;
        SetScale(next);
        scroll.Offset = new Vector((offset.X + viewport.Width / 2) * ratio - viewport.Width / 2,
            (offset.Y + viewport.Height / 2) * ratio - viewport.Height / 2);
    }

    private void SetScale(double value)
    {
        scale = value;
        image.Width = width * value;
        image.Height = height * value;
    }

    public Task WaitForCloseAsync(CancellationToken ct) => close.Task.WaitAsync(ct);

    public void Dispose()
    {
        image.Source = null;
        try
        {
            using var frame = bitmap.Lock();
            var blank = new byte[width * 4];
            for (int y = 0; y < height; y++) Marshal.Copy(blank, 0, IntPtr.Add(frame.Address, y * frame.RowBytes), blank.Length);
        }
        finally { bitmap.Dispose(); }
    }
}
