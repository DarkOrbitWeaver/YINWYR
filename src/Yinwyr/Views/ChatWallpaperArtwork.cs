using System.Runtime.InteropServices;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

internal static class ChatWallpaperArtwork
{
    internal static readonly ChatWallpaperKind[] Presets =
        [ChatWallpaperKind.Theme, ChatWallpaperKind.Moontrail, ChatWallpaperKind.Snowfield, ChatWallpaperKind.NightPines, ChatWallpaperKind.Plain];

    private static readonly Lazy<Bitmap> Moontrail = new(() => Load("moontrail.webp"));
    private static readonly Lazy<Bitmap> Snowfield = new(() => Load("snowfield.webp"));
    private static readonly Lazy<Bitmap> NightPines = new(() => Load("night-pines.jpg"));

    internal static string Name(ChatWallpaperKind kind) => kind switch
    {
        ChatWallpaperKind.Theme => "Default",
        ChatWallpaperKind.Moontrail => "Moontrail",
        ChatWallpaperKind.Snowfield => "Snowfield",
        ChatWallpaperKind.NightPines => "Night pines",
        ChatWallpaperKind.Custom => "Your photo",
        ChatWallpaperKind.Inherit => "Use app wallpaper",
        _ => "No wallpaper"
    };

    internal static Bitmap? GetImage(ChatWallpaperKind kind, string theme, Bitmap? custom = null) => kind switch
    {
        ChatWallpaperKind.Theme => theme == UiTheme.Snow ? Snowfield.Value : Moontrail.Value,
        ChatWallpaperKind.Moontrail => Moontrail.Value,
        ChatWallpaperKind.Snowfield => Snowfield.Value,
        ChatWallpaperKind.NightPines => NightPines.Value,
        ChatWallpaperKind.Custom => custom,
        _ => null
    };

    internal static double Opacity(ChatWallpaperKind kind, string theme) => (kind, theme == UiTheme.Snow) switch
    {
        (ChatWallpaperKind.Theme, false) => 0.65,
        (ChatWallpaperKind.Theme, true) => 0.60,
        (ChatWallpaperKind.Snowfield, false) => 0.12,
        (ChatWallpaperKind.Snowfield, true) => 0.68,
        (ChatWallpaperKind.Moontrail or ChatWallpaperKind.NightPines, true) => 0.18,
        (ChatWallpaperKind.Custom, false) => 0.42,
        (ChatWallpaperKind.Custom, true) => 0.26,
        _ => 0.56
    };

    private static Bitmap Load(string name)
    {
        using var stream = AssetLoader.Open(new Uri($"avares://Yinwyr/Assets/Wallpapers/{name}"));
        return new Bitmap(stream);
    }

    internal static byte[] PreparePhoto(string fileName, byte[] bytes, CancellationToken ct)
    {
        using var decoded = AttachmentImageDecoder.DecodeThumbnail(bytes, ct, 1600, fileName);
        var info = new SKImageInfo(decoded.Width, decoded.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        if (bitmap.GetPixels() == IntPtr.Zero) throw new IOException("Couldn't allocate the wallpaper image.");
        try
        {
            for (int y = 0; y < decoded.Height; y++)
            {
                ct.ThrowIfCancellationRequested();
                Marshal.Copy(decoded.Pixels, y * decoded.Width * 4,
                    IntPtr.Add(bitmap.GetPixels(), y * bitmap.RowBytes), decoded.Width * 4);
            }
            using var image = SKImage.FromBitmap(bitmap);
            using var jpeg = image.Encode(SKEncodedImageFormat.Jpeg, 84)
                ?? throw new IOException("Couldn't encode the wallpaper image.");
            if (jpeg.Size > EncryptedVault.MaxWallpaperImageBytes)
                throw new InvalidDataException("The wallpaper is too large.");
            return jpeg.ToArray();
        }
        finally { bitmap.Erase(SKColors.Transparent); }
    }
}
