using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Yinwyr.Core.Crypto;

namespace Yinwyr.Controls;

// Renders an ISO/IEC 18004 QR matrix from QrCodeCodec as crisp high-contrast modules
// on a clean white surface so phone and desktop cameras scan reliably in every theme.
public sealed class QrCodeView : Control
{
    private static readonly SolidColorBrush PaperBrush = new(Color.FromRgb(255, 255, 255));
    private static readonly SolidColorBrush InkBrush = new(Color.FromRgb(8, 8, 8));
    private static readonly Pen FramePen = new(new SolidColorBrush(Color.FromArgb(36, 128, 128, 128)), 1);

    public static readonly StyledProperty<string?> PayloadProperty =
        AvaloniaProperty.Register<QrCodeView, string?>(nameof(Payload));

    public static readonly StyledProperty<int> QuietModulesProperty =
        AvaloniaProperty.Register<QrCodeView, int>(nameof(QuietModules), 4);

    private bool[,]? modules;

    static QrCodeView()
    {
        AffectsRender<QrCodeView>(PayloadProperty, QuietModulesProperty);
        AffectsMeasure<QrCodeView>(PayloadProperty, QuietModulesProperty);
    }

    public QrCodeView()
    {
        Width = 192;
        Height = 192;
        MinWidth = 140;
        MinHeight = 140;
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
    }

    public string? Payload
    {
        get => GetValue(PayloadProperty);
        set => SetValue(PayloadProperty, value);
    }

    public int QuietModules
    {
        get => GetValue(QuietModulesProperty);
        set => SetValue(QuietModulesProperty, Math.Clamp(value, 0, 8));
    }

    public bool HasCode => modules is not null;

    public int ModuleCount => modules?.GetLength(0) ?? 0;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PayloadProperty || change.Property == QuietModulesProperty)
            RebuildMatrix();
    }

    private void RebuildMatrix()
    {
        string? payload = Payload;
        if (string.IsNullOrWhiteSpace(payload))
        {
            modules = null;
            return;
        }
        try
        {
            modules = QrCodeCodec.EncodeWithQuietZone(payload, QuietModules);
        }
        catch (ArgumentException)
        {
            modules = null;
        }
        catch (InvalidOperationException)
        {
            modules = null;
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double side = double.IsFinite(availableSize.Width) && double.IsFinite(availableSize.Height)
            ? Math.Min(availableSize.Width, availableSize.Height)
            : 192;
        side = Math.Clamp(side, 140, 260);
        return new Size(side, side);
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width < 8 || bounds.Height < 8) return;

        double side = Math.Min(bounds.Width, bounds.Height);
        var box = new Rect((bounds.Width - side) / 2, (bounds.Height - side) / 2, side, side);
        context.DrawRectangle(PaperBrush, FramePen, box, 12, 12);

        var grid = modules;
        if (grid is null) return;

        int n = grid.GetLength(0);
        if (n <= 0) return;

        double pad = 6;
        double inner = Math.Max(1, side - pad * 2);
        double moduleSize = inner / n;
        double originX = box.X + pad;
        double originY = box.Y + pad;

        for (int y = 0; y < n; y++)
        {
            int x = 0;
            while (x < n)
            {
                if (!grid[x, y])
                {
                    x++;
                    continue;
                }
                int start = x;
                while (x < n && grid[x, y]) x++;
                double rx = Math.Round(originX + start * moduleSize);
                double ry = Math.Round(originY + y * moduleSize);
                double rx2 = Math.Round(originX + x * moduleSize);
                double ry2 = Math.Round(originY + (y + 1) * moduleSize);
                if (rx2 > rx && ry2 > ry)
                    context.FillRectangle(InkBrush, new Rect(rx, ry, rx2 - rx, ry2 - ry));
            }
        }
    }
}
