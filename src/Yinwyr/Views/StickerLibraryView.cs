using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

internal sealed record StickerEntry(LocalSticker Sticker, byte[] Png);
internal enum StickerAction { Select, Favorite, Delete, Create }

internal sealed class StickerCreationView : UserControl, IDisposable
{
    private readonly WriteableBitmap bitmap;
    private readonly Image image;
    private readonly TaskCompletionSource<string?> result = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public StickerCreationView(byte[] png, string initialName)
    {
        LocalSticker.ValidatePng(png);
        using var decoded = AttachmentImageDecoder.Decode(png);
        bitmap = AttachmentBitmap.Create(decoded);
        image = new Image { Source = bitmap, Width = 160, Height = 160, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center };
        var name = new TextBox { Text = initialName, PlaceholderText = "Sticker name", MaxLength = 48 };
        name.Classes.Add("login");
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var save = new Button { Content = "Save sticker", HorizontalAlignment = HorizontalAlignment.Stretch };
        save.Classes.Add("primary");
        save.Click += (_, _) =>
        {
            string value = (name.Text ?? "").Trim();
            try { LocalSticker.ValidateName(value); result.TrySetResult(value); }
            catch (InvalidDataException ex) { error.Text = ex.Message; error.IsVisible = true; }
        };
        var cancel = new Button { Content = "Cancel", HorizontalAlignment = HorizontalAlignment.Stretch };
        cancel.Classes.Add("secondary");
        cancel.Click += (_, _) => result.TrySetResult(null);
        Content = AccountHost.Page("Create sticker", "Save this image to your local sticker library.", image, name, error, save, cancel);
    }

    public Task<string?> WaitForNameAsync(CancellationToken ct) => result.Task.WaitAsync(ct);
    public void Dispose() { image.Source = null; AttachmentBitmap.ClearAndDispose(bitmap); }
}
