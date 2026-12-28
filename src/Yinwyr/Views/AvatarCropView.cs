using System.Security.Cryptography;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Yinwyr.Controls;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

// Circular avatar cropper (centered window on PC, full-screen on Android).
internal sealed class AvatarCropView : UserControl
{
    private const int OutputSize = 512;
    private readonly WriteableBitmap sourceBitmap;
    private readonly CropCanvas canvas;
    private readonly Slider zoomSlider;
    private readonly Action<byte[]?> onComplete;
    private readonly Action? onCancel;
    private bool completed;

    public AvatarCropView(byte[] sourceBytes, Action<byte[]?> onComplete, Action? onCancel)
    {
        this.onComplete = onComplete;
        this.onCancel = onCancel;
        sourceBitmap = DecodeSource(sourceBytes);

        bool isAndroid = OperatingSystem.IsAndroid();
        Background = Palette.Canvas;

        var title = new TextBlock
        {
            Text = "Crop photo",
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            Foreground = Palette.Primary,
            VerticalAlignment = VerticalAlignment.Center
        };

        Control header;
        if (isAndroid)
        {
            var backBtn = new Button
            {
                Content = Icons.Stroke(Icons.ChevronLeft, 20, Palette.Primary),
                Width = 44,
                Height = 44,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            backBtn.Classes.Add("icon-btn");
            AutomationProperties.SetName(backBtn, "Back");
            backBtn.Click += (_, _) => Cancel();

            var saveTop = new Button
            {
                Content = "Save",
                MinHeight = 40,
                Padding = new Thickness(18, 6),
                VerticalAlignment = VerticalAlignment.Center
            };
            saveTop.Classes.Add("primary");
            AutomationProperties.SetName(saveTop, "Save photo");
            saveTop.Click += (_, _) => Save();

            var headerGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                ColumnSpacing = 8,
                Margin = new Thickness(12, 10, 14, 10)
            };
            headerGrid.Children.Add(backBtn);
            Grid.SetColumn(title, 1);
            headerGrid.Children.Add(title);
            Grid.SetColumn(saveTop, 2);
            headerGrid.Children.Add(saveTop);

            header = new Border
            {
                Background = Palette.Chrome,
                BorderBrush = Palette.Divider,
                BorderThickness = new Thickness(0, 0, 0, 1),
                MinHeight = 58,
                Child = headerGrid
            };
        }
        else
        {
            header = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock
                    {
                        Text = "Crop photo",
                        FontSize = 19,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = Palette.Primary
                    },
                    new TextBlock
                    {
                        Text = "Drag to reposition",
                        FontSize = 13,
                        Foreground = Palette.Secondary
                    }
                }
            };
        }

        canvas = new CropCanvas(sourceBitmap)
        {
            Width = isAndroid ? 300 : 296,
            Height = isAndroid ? 300 : 296,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var zoomOutBtn = new Button
        {
            Content = Icons.Stroke(Icons.ZoomOut, 17, Palette.Secondary),
            Width = 38,
            Height = 38,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        zoomOutBtn.Classes.Add("icon-btn");
        AutomationProperties.SetName(zoomOutBtn, "Zoom out");

        var zoomInBtn = new Button
        {
            Content = Icons.Stroke(Icons.ZoomIn, 17, Palette.Secondary),
            Width = 38,
            Height = 38,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        zoomInBtn.Classes.Add("icon-btn");
        AutomationProperties.SetName(zoomInBtn, "Zoom in");

        zoomSlider = new Slider
        {
            Minimum = 1.0,
            Maximum = 4.0,
            Value = 1.0,
            MinWidth = 160,
            Width = isAndroid ? 220 : 200,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(zoomSlider, "Zoom");

        zoomOutBtn.Click += (_, _) => zoomSlider.Value = Math.Max(zoomSlider.Minimum, zoomSlider.Value - 0.25);
        zoomInBtn.Click += (_, _) => zoomSlider.Value = Math.Min(zoomSlider.Maximum, zoomSlider.Value + 0.25);
        zoomSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty)
                canvas.SetZoom(zoomSlider.Value);
        };
        canvas.ZoomChanged = value =>
        {
            if (Math.Abs(zoomSlider.Value - value) > 0.001)
                zoomSlider.Value = value;
        };

        var zoomRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { zoomOutBtn, zoomSlider, zoomInBtn }
        };

        var contentStack = new StackPanel
        {
            Spacing = isAndroid ? 22 : 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = isAndroid ? new Thickness(20, 16, 20, 28) : new Thickness(24, 18, 24, 22),
            Children =
            {
                canvas,
                zoomRow
            }
        };

        if (!isAndroid)
        {
            var cancelBtn = new Button
            {
                Content = "Cancel",
                MinHeight = 40,
                MinWidth = 96,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            cancelBtn.Classes.Add("secondary");
            cancelBtn.Click += (_, _) => Cancel();

            var saveBtn = new Button
            {
                Content = "Save",
                MinHeight = 40,
                MinWidth = 120,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            saveBtn.Classes.Add("primary");
            AutomationProperties.SetName(saveBtn, "Save photo");
            saveBtn.Click += (_, _) => Save();

            var buttonRow = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,*"),
                ColumnSpacing = 10,
                Margin = new Thickness(0, 4, 0, 0),
                Children = { cancelBtn, saveBtn }
            };
            Grid.SetColumn(saveBtn, 1);
            contentStack.Children.Add(buttonRow);
        }

        if (isAndroid)
        {
            var rootGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
            rootGrid.Children.Add(header);
            var scroll = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = contentStack
            };
            Grid.SetRow(scroll, 1);
            rootGrid.Children.Add(scroll);
            Content = rootGrid;
        }
        else
        {
            var root = new StackPanel { Spacing = 6, Children = { header, contentStack } };
            Content = root;
        }

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Cancel();
                e.Handled = true;
            }
        };
    }

    public void Cancel() => Finish(null);

    private void Save()
    {
        try
        {
            byte[] cropped = RenderCroppedPng();
            Finish(cropped);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ArgumentException)
        {
            Finish(null);
        }
    }

    private void Finish(byte[]? result)
    {
        if (completed) return;
        completed = true;
        AttachmentBitmap.ClearAndDispose(sourceBitmap);
        onComplete(result);
    }

    private byte[] RenderCroppedPng()
    {
        var srcRect = canvas.GetSourceCropRect();
        var bitmap = new RenderTargetBitmap(new PixelSize(OutputSize, OutputSize), new Vector(96, 96));
        using (var ctx = bitmap.CreateDrawingContext())
        {
            ctx.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, OutputSize, OutputSize));
            ctx.DrawImage(sourceBitmap, srcRect, new Rect(0, 0, OutputSize, OutputSize));
        }
        using var ms = new MemoryStream();
        bitmap.Save(ms, PngBitmapEncoderOptions.Default);
        bitmap.Dispose();
        return ms.ToArray();
    }

    private static WriteableBitmap DecodeSource(byte[] sourceBytes)
    {
        using var decoded = AttachmentImageDecoder.DecodeThumbnail(sourceBytes, CancellationToken.None, 1024);
        return AttachmentBitmap.Create(decoded);
    }

    // Opens in a window on PC or full-screen on Android.
    public static async Task<byte[]?> ShowAsync(
        Control owner,
        byte[] sourceBytes,
        Func<Func<Action<byte[]?>, Action, Control>, Task<byte[]?>>? showFullScreenAsync = null)
    {
        if (OperatingSystem.IsAndroid() && showFullScreenAsync is not null)
        {
            return await showFullScreenAsync((onDone, onDismiss) =>
            {
                return new AvatarCropView(sourceBytes, onDone, onDismiss);
            });
        }

        var tcs = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Window? dialog = null;
        AvatarCropView? view = null;

        if (OperatingSystem.IsAndroid())
        {
            dialog = new Window
            {
                Title = "Crop photo",
                Width = double.NaN,
                Height = double.NaN,
                WindowState = WindowState.Maximized,
                Background = Palette.Canvas,
                RequestedThemeVariant = UiTheme.Current == UiTheme.Snow
                    ? Avalonia.Styling.ThemeVariant.Light
                    : Avalonia.Styling.ThemeVariant.Dark
            };
        }
        else
        {
            dialog = new Window
            {
                Title = "Crop photo",
                Width = 408,
                Height = 548,
                CanResize = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = Palette.Panel,
                RequestedThemeVariant = UiTheme.Current == UiTheme.Snow
                    ? Avalonia.Styling.ThemeVariant.Light
                    : Avalonia.Styling.ThemeVariant.Dark
            };
        }

        view = new AvatarCropView(
            sourceBytes,
            result =>
            {
                tcs.TrySetResult(result);
                try { dialog.Close(); } catch (InvalidOperationException) { }
            },
            () =>
            {
                tcs.TrySetResult(null);
                try { dialog.Close(); } catch (InvalidOperationException) { }
            });

        dialog.Content = view;
        dialog.Closed += (_, _) =>
        {
            view.Cancel();
            tcs.TrySetResult(null);
        };

        if (TopLevel.GetTopLevel(owner) is Window ownerWin && !ReferenceEquals(ownerWin, dialog))
        {
            dialog.Opened += (_, _) => (ownerWin as MainWindow)?.NotifyChildWindowOpened(dialog);
            await dialog.ShowDialog(ownerWin);
        }
        else
        {
            dialog.Show();
        }

        return await tcs.Task;
    }

    private sealed class CropCanvas : Control
    {
        private readonly WriteableBitmap bitmap;
        private double zoom = 1.0;
        private double offsetX;
        private double offsetY;
        private Point? dragOrigin;
        private double dragStartX;
        private double dragStartY;

        public Action<double>? ZoomChanged;

        public CropCanvas(WriteableBitmap bitmap)
        {
            this.bitmap = bitmap;
            ClipToBounds = true;
            PointerWheelChanged += (_, e) =>
            {
                double next = Math.Clamp(zoom + (e.Delta.Y > 0 ? 0.12 : -0.12), 1.0, 4.0);
                if (Math.Abs(next - zoom) < 0.001) return;
                SetZoom(next);
                ZoomChanged?.Invoke(next);
                e.Handled = true;
            };
        }

        public void SetZoom(double newZoom)
        {
            zoom = Math.Clamp(newZoom, 1.0, 4.0);
            ClampOffsets();
            InvalidateVisual();
        }



        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            dragOrigin = e.GetPosition(this);
            dragStartX = offsetX;
            dragStartY = offsetY;
            e.Pointer.Capture(this);
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (dragOrigin is not { } start) return;
            var cur = e.GetPosition(this);
            offsetX = dragStartX + (cur.X - start.X);
            offsetY = dragStartY + (cur.Y - start.Y);
            ClampOffsets();
            InvalidateVisual();
            e.Handled = true;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (dragOrigin is null) return;
            dragOrigin = null;
            e.Pointer.Capture(null);
            e.Handled = true;
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            base.OnPointerCaptureLost(e);
            dragOrigin = null;
        }

        private double ApertureSide => Math.Min(Bounds.Width, Bounds.Height) * 0.88;
        private double ApertureRadius => ApertureSide / 2.0;

        private (double drawW, double drawH, double drawX, double drawY) ComputeImageRect()
        {
            double side = Math.Min(Bounds.Width, Bounds.Height);
            double ap = ApertureSide;
            double imgW = bitmap.PixelSize.Width;
            double imgH = bitmap.PixelSize.Height;
            double baseScale = Math.Max(ap / imgW, ap / imgH);
            double drawW = imgW * baseScale * zoom;
            double drawH = imgH * baseScale * zoom;
            double drawX = (Bounds.Width - drawW) / 2.0 + offsetX;
            double drawY = (Bounds.Height - drawH) / 2.0 + offsetY;
            _ = side;
            return (drawW, drawH, drawX, drawY);
        }

        private void ClampOffsets()
        {
            double ap = ApertureSide;
            if (ap <= 0) return;
            double imgW = bitmap.PixelSize.Width;
            double imgH = bitmap.PixelSize.Height;
            double baseScale = Math.Max(ap / imgW, ap / imgH);
            double drawW = imgW * baseScale * zoom;
            double drawH = imgH * baseScale * zoom;
            double maxX = Math.Max(0, (drawW - ap) / 2.0);
            double maxY = Math.Max(0, (drawH - ap) / 2.0);
            offsetX = Math.Clamp(offsetX, -maxX, maxX);
            offsetY = Math.Clamp(offsetY, -maxY, maxY);
        }

        public Rect GetSourceCropRect()
        {
            ClampOffsets();
            double ap = ApertureSide;
            double apX = (Bounds.Width - ap) / 2.0;
            double apY = (Bounds.Height - ap) / 2.0;
            var (drawW, drawH, drawX, drawY) = ComputeImageRect();
            double imgW = bitmap.PixelSize.Width;
            double imgH = bitmap.PixelSize.Height;

            double scaleX = imgW / drawW;
            double scaleY = imgH / drawH;
            double sx = (apX - drawX) * scaleX;
            double sy = (apY - drawY) * scaleY;
            double sw = ap * scaleX;
            double sh = ap * scaleY;
            double size = Math.Min(Math.Min(sw, sh), Math.Min(imgW, imgH));
            sx = Math.Clamp(sx, 0, Math.Max(0, imgW - size));
            sy = Math.Clamp(sy, 0, Math.Max(0, imgH - size));
            return new Rect(sx, sy, size, size);
        }

        public override void Render(DrawingContext context)
        {
            var bounds = new Rect(Bounds.Size);
            double side = Math.Min(bounds.Width, bounds.Height);
            if (side < 16) return;

            context.DrawRectangle(Palette.Inset, new Pen(Palette.Stroke, 1), bounds, 14, 14);

            ClampOffsets();
            var (drawW, drawH, drawX, drawY) = ComputeImageRect();
            context.DrawImage(bitmap, new Rect(0, 0, bitmap.PixelSize.Width, bitmap.PixelSize.Height), new Rect(drawX, drawY, drawW, drawH));

            // Dim outside the circular crop area
            double ap = ApertureSide;
            double apX = (bounds.Width - ap) / 2.0;
            double apY = (bounds.Height - ap) / 2.0;
            var aperture = new Rect(apX, apY, ap, ap);

            var overlayGeo = new CombinedGeometry(GeometryCombineMode.Exclude,
                new RectangleGeometry(bounds),
                new EllipseGeometry(aperture));
            context.DrawGeometry(Palette.Scrim, null, overlayGeo);

            // crop ring
            context.DrawEllipse(null, new Pen(Brushes.White, 2), aperture.Center, ApertureRadius, ApertureRadius);
        }

    }
}
