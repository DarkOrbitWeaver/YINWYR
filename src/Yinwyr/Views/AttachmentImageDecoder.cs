using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SkiaSharp;
using Yinwyr.Core.Media;

namespace Yinwyr.Views;

// Decode only a bounded, single-frame raster after the attachment has authenticated.
internal static class AttachmentImageDecoder
{
    private const int MaxEncodedBytes = 8 * 1024 * 1024;
    private const int MaxSourceDimension = 8192;
    private const long MaxSourcePixels = 24_000_000;
    private const int MaxDisplayDimension = 4096;
    private const long MaxDisplayPixels = 4_194_304;
    private static readonly SemaphoreSlim DecodeGate = new(2, 2);

    public static DecodedAttachmentImage Decode(byte[] encoded, CancellationToken ct = default, string? fileName = null) =>
        Decode(encoded, MaxDisplayDimension, ct, fileName);

    private static DecodedAttachmentImage Decode(byte[] encoded, int preferredEdge, CancellationToken ct,
        string? fileName = null)
    {
        ct.ThrowIfCancellationRequested();
        AttachmentMediaBudget.ValidateImage(encoded, fileName, ct);
        DecodeGate.Wait(ct);
        try
        {
        if (encoded.Length is < 12 or > MaxEncodedBytes || !IsSupportedSignature(encoded))
            throw new InvalidDataException("This image format cannot be previewed.");
        using var stream = new MemoryStream(encoded, writable: false);
        using var codec = SKCodec.Create(stream) ?? throw new InvalidDataException("The image is invalid.");
        // Skia reports zero frames for a still image. Animated GIF/WebP decode
        // their first frame only, as a bounded still preview.
        bool animated = codec.FrameCount > 0;
        if (codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Webp or SKEncodedImageFormat.Gif) ||
            (animated && codec.EncodedFormat is not (SKEncodedImageFormat.Gif or SKEncodedImageFormat.Webp)))
            throw new InvalidDataException("This image format cannot be previewed.");
        var source = codec.Info;
        if (source.Width is < 1 or > MaxSourceDimension || source.Height is < 1 or > MaxSourceDimension ||
            (long)source.Width * source.Height > MaxSourcePixels) throw new InvalidDataException("The image is too large to preview.");

        var size = new SKSizeI(source.Width, source.Height);
        for (float scale = 0.5f; scale >= 0.125f &&
            (!Fits(size) || Math.Max(size.Width, size.Height) > preferredEdge); scale /= 2)
            size = codec.GetScaledDimensions(scale);
        if (!Fits(size)) throw new InvalidDataException("The image is too large to preview on this device.");

        int origin = (int)codec.EncodedOrigin;
        if (origin is < 1 or > 8) throw new InvalidDataException("The image orientation is invalid.");
        byte[] pixels = new byte[checked(size.Width * size.Height * 4)];
        try
        {
            var info = new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            if (codec.GetPixels(info, pixels) != SKCodecResult.Success)
                throw new InvalidDataException("The image could not be decoded completely.");
            ct.ThrowIfCancellationRequested();
            if (origin == 1)
            {
                var result = new DecodedAttachmentImage(size.Width, size.Height, pixels);
                pixels = [];
                return result;
            }

            int width = origin >= 5 ? size.Height : size.Width, height = origin >= 5 ? size.Width : size.Height;
            byte[] oriented = new byte[pixels.Length];
            try
            {
                var input = MemoryMarshal.Cast<byte, uint>(pixels);
                var output = MemoryMarshal.Cast<byte, uint>(oriented.AsSpan());
                for (int y = 0; y < size.Height; y++)
                {
                    ct.ThrowIfCancellationRequested();
                    for (int x = 0; x < size.Width; x++)
                    {
                        var (dx, dy) = origin switch
                        {
                            2 => (size.Width - 1 - x, y),
                            3 => (size.Width - 1 - x, size.Height - 1 - y),
                            4 => (x, size.Height - 1 - y),
                            5 => (y, x),
                            6 => (size.Height - 1 - y, x),
                            7 => (size.Height - 1 - y, size.Width - 1 - x),
                            8 => (y, size.Width - 1 - x),
                            _ => throw new InvalidDataException("The image orientation is invalid.")
                        };
                        output[dy * width + dx] = input[y * size.Width + x];
                    }
                }
                var result = new DecodedAttachmentImage(width, height, oriented);
                oriented = [];
                return result;
            }
            finally { CryptographicOperations.ZeroMemory(oriented); }
        }
        finally { CryptographicOperations.ZeroMemory(pixels); }
        }
        finally { DecodeGate.Release(); }
    }

    public static DecodedAttachmentImage DecodeThumbnail(byte[] encoded, CancellationToken ct, int maxEdge = 160,
        string? fileName = null)
    {
        using var source = Decode(encoded, maxEdge * 2, ct, fileName);
        double scale = Math.Min(1, maxEdge / (double)Math.Max(source.Width, source.Height));
        int width = Math.Max(1, (int)(source.Width * scale));
        int height = Math.Max(1, (int)(source.Height * scale));
        byte[] pixels = new byte[width * height * 4];
        try
        {
            for (int y = 0; y < height; y++)
            {
                ct.ThrowIfCancellationRequested();
                int sourceY = y * source.Height / height;
                for (int x = 0; x < width; x++)
                {
                    int sourceX = x * source.Width / width;
                    source.Pixels.AsSpan((sourceY * source.Width + sourceX) * 4, 4)
                        .CopyTo(pixels.AsSpan((y * width + x) * 4, 4));
                }
            }
            var thumbnail = new DecodedAttachmentImage(width, height, pixels);
            pixels = [];
            return thumbnail;
        }
        finally { CryptographicOperations.ZeroMemory(pixels); }
    }

    private static bool Fits(SKSizeI size) => size.Width is > 0 and <= MaxDisplayDimension &&
        size.Height is > 0 and <= MaxDisplayDimension && (long)size.Width * size.Height <= MaxDisplayPixels;

    private static bool IsSupportedSignature(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a }) ||
        bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff ||
        bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8) ||
        bytes[..6].SequenceEqual("GIF87a"u8) || bytes[..6].SequenceEqual("GIF89a"u8);
}

internal sealed class DecodedAttachmentImage : IDisposable
{
#if YINWYR_PERFORMANCE_TRACE
    private static long liveBytes;
    private static long peakBytes;
    private int disposed;
#endif

    public DecodedAttachmentImage(int width, int height, byte[] pixels)
    {
        Width = width;
        Height = height;
        Pixels = pixels;
#if YINWYR_PERFORMANCE_TRACE
        long current = Interlocked.Add(ref liveBytes, pixels.Length);
        long peak = Volatile.Read(ref peakBytes);
        while (current > peak)
        {
            long previous = Interlocked.CompareExchange(ref peakBytes, current, peak);
            if (previous == peak) break;
            peak = previous;
        }
        Yinwyr.Core.PerformanceTrace.Record("decoded-live-bytes", current, Volatile.Read(ref peakBytes));
#endif
    }

    public int Width { get; }
    public int Height { get; }
    public byte[] Pixels { get; }

    public void Dispose()
    {
#if YINWYR_PERFORMANCE_TRACE
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
#endif
        CryptographicOperations.ZeroMemory(Pixels);
#if YINWYR_PERFORMANCE_TRACE
        long current = Interlocked.Add(ref liveBytes, -Pixels.Length);
        Yinwyr.Core.PerformanceTrace.Record("decoded-live-bytes", current, Volatile.Read(ref peakBytes));
#endif
    }
}
