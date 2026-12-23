using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SkiaSharp;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

internal static class StickerImageEncoder
{
    public static byte[] Create(byte[] source, CancellationToken ct)
    {
        using var decoded = AttachmentImageDecoder.Decode(source, ct);
        var info = new SKImageInfo(decoded.Width, decoded.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var original = new SKBitmap(info);
        try
        {
            if (original.GetPixels() == 0) throw new IOException("Couldn't allocate the sticker image.");
            for (int y = 0; y < decoded.Height; y++)
                Marshal.Copy(decoded.Pixels, y * decoded.Width * 4, IntPtr.Add(original.GetPixels(), y * original.RowBytes), decoded.Width * 4);
            float scale = Math.Min(1, (float)LocalSticker.MaxDimension / Math.Max(decoded.Width, decoded.Height));
            int width = Math.Max(1, (int)Math.Round(decoded.Width * scale));
            int height = Math.Max(1, (int)Math.Round(decoded.Height * scale));
            var targetInfo = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var resized = original.Resize(targetInfo, new SKSamplingOptions(SKFilterMode.Linear))
                ?? throw new IOException("Couldn't resize the sticker image.");
            try
            {
                ct.ThrowIfCancellationRequested();
                byte[] encoded;
                using (var image = SKImage.FromBitmap(resized))
                using (var data = image.Encode(SKEncodedImageFormat.Png, 100) ?? throw new IOException("Couldn't encode the sticker image."))
                    encoded = data.ToArray();
                try
                {
                    byte[] png = StripMetadata(encoded);
                    try { LocalSticker.ValidatePng(png); return png; }
                    catch { CryptographicOperations.ZeroMemory(png); throw; }
                }
                finally { CryptographicOperations.ZeroMemory(encoded); }
            }
            finally { resized.Erase(SKColors.Transparent); }
        }
        finally { original.Erase(SKColors.Transparent); }
    }

    // The encoder may add color metadata. Keep only the chunks required for an RGBA image.
    private static byte[] StripMetadata(byte[] encoded)
    {
        using var output = new MemoryStream(encoded.Length);
        try
        {
            if (encoded.Length < 45) throw new InvalidDataException("Invalid encoded sticker.");
            output.Write(encoded, 0, 8);
            for (int offset = 8; offset <= encoded.Length - 12;)
            {
                uint size = BinaryPrimitives.ReadUInt32BigEndian(encoded.AsSpan(offset));
                if (size > encoded.Length - offset - 12) throw new InvalidDataException("Invalid encoded sticker.");
                var type = encoded.AsSpan(offset + 4, 4);
                if (type.SequenceEqual("IHDR"u8) || type.SequenceEqual("IDAT"u8) || type.SequenceEqual("IEND"u8))
                    output.Write(encoded, offset, (int)size + 12);
                offset += (int)size + 12;
            }
            return output.ToArray();
        }
        finally { CryptographicOperations.ZeroMemory(output.GetBuffer().AsSpan(0, (int)output.Length)); }
    }
}
