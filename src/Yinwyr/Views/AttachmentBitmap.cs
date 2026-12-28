using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Yinwyr.Core;
#if YINWYR_PERFORMANCE_TRACE
using System.Runtime.CompilerServices;
#endif

namespace Yinwyr.Views;

internal static class AttachmentBitmap
{
    private static readonly byte[] Blank = new byte[64 * 1024];
#if YINWYR_PERFORMANCE_TRACE
    private sealed record BitmapSize(long Bytes);
    private static readonly ConditionalWeakTable<WriteableBitmap, BitmapSize> Sizes = new();
    private static long liveBytes;
    private static long peakBytes;

    private static void Track(WriteableBitmap bitmap, long bytes)
    {
        Sizes.Add(bitmap, new BitmapSize(bytes));
        long current = Interlocked.Add(ref liveBytes, bytes);
        long peak = Volatile.Read(ref peakBytes);
        while (current > peak)
        {
            long previous = Interlocked.CompareExchange(ref peakBytes, current, peak);
            if (previous == peak) break;
            peak = previous;
        }
        PerformanceTrace.Record("attachment-bitmap-pixel-bytes", current, Volatile.Read(ref peakBytes));
    }

    private static void Untrack(WriteableBitmap bitmap)
    {
        if (!Sizes.TryGetValue(bitmap, out var size) || !Sizes.Remove(bitmap)) return;
        long current = Interlocked.Add(ref liveBytes, -size.Bytes);
        PerformanceTrace.Record("attachment-bitmap-pixel-bytes", current, Volatile.Read(ref peakBytes));
    }
#endif

    public static WriteableBitmap Create(DecodedAttachmentImage decoded)
    {
#if YINWYR_PERFORMANCE_TRACE
        long started = PerformanceTrace.Timestamp();
#endif
        var bitmap = new WriteableBitmap(new PixelSize(decoded.Width, decoded.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        try
        {
            using var frame = bitmap.Lock();
            int rowBytes = checked(decoded.Width * 4);
            if (rowBytes == frame.RowBytes)
                Marshal.Copy(decoded.Pixels, 0, frame.Address, checked(rowBytes * decoded.Height));
            else
                for (int y = 0; y < decoded.Height; y++)
                    Marshal.Copy(decoded.Pixels, y * rowBytes, IntPtr.Add(frame.Address, y * frame.RowBytes), rowBytes);
#if YINWYR_PERFORMANCE_TRACE
            Track(bitmap, checked((long)frame.RowBytes * decoded.Height));
            PerformanceTrace.Record("bitmap-copy-us", PerformanceTrace.Microseconds(started, PerformanceTrace.Timestamp()),
                checked((long)rowBytes * decoded.Height));
#endif
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }

    public static void ClearAndDispose(WriteableBitmap bitmap)
    {
#if YINWYR_PERFORMANCE_TRACE
        long started = PerformanceTrace.Timestamp();
#endif
        try
        {
            using var frame = bitmap.Lock();
            int length = checked((frame.Size.Height - 1) * frame.RowBytes + frame.Size.Width * 4);
            for (int offset = 0; offset < length; offset += Blank.Length)
                Marshal.Copy(Blank, 0, IntPtr.Add(frame.Address, offset), Math.Min(Blank.Length, length - offset));
        }
        finally
        {
            bitmap.Dispose();
#if YINWYR_PERFORMANCE_TRACE
            Untrack(bitmap);
            PerformanceTrace.Record("bitmap-clear-dispose-us", PerformanceTrace.Microseconds(started, PerformanceTrace.Timestamp()));
#endif
        }
    }
}
