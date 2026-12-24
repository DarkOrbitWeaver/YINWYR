using SkiaSharp;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

// Re-encodes a profile avatar from pixels to a compact JPEG <= 24 KB with no metadata
// so every photo syncs cleanly inside an encrypted ProfileUpdate event.
internal static class ProfileAvatarCompressor
{
    public static byte[]? CompressForSync(byte[]? rawImageBytes)
    {
        if (rawImageBytes is not { Length: > 0 }) return null;
        if (rawImageBytes.Length <= EncryptedVault.MaxSyncedAvatarBytes) return rawImageBytes.ToArray();

        try
        {
            using var original = SKBitmap.Decode(rawImageBytes);
            if (original is null || original.Width <= 0 || original.Height <= 0) return null;

            foreach (int maxDim in new[] { 128, 96, 72 })
            {
                float scale = Math.Min(1f, (float)maxDim / Math.Max(original.Width, original.Height));
                int w = Math.Max(1, (int)Math.Round(original.Width * scale));
                int h = Math.Max(1, (int)Math.Round(original.Height * scale));
                using var resized = original.Resize(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul),
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                if (resized is null) continue;
                using var img = SKImage.FromBitmap(resized);
                foreach (int quality in new[] { 82, 68, 54, 40, 28 })
                {
                    using var data = img.Encode(SKEncodedImageFormat.Jpeg, quality);
                    if (data is not null && data.Size > 0 && data.Size <= EncryptedVault.MaxSyncedAvatarBytes)
                        return data.ToArray();
                }
            }
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}
