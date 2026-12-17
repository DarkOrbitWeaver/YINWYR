using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Yinwyr.Views;

internal static class AttachmentBitmap
{
    public static WriteableBitmap Create(DecodedAttachmentImage decoded)
    {
        var bitmap = new WriteableBitmap(new PixelSize(decoded.Width, decoded.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        try
        {
            using var frame = bitmap.Lock();
            for (int y = 0; y < decoded.Height; y++)
                Marshal.Copy(decoded.Pixels, y * decoded.Width * 4, IntPtr.Add(frame.Address, y * frame.RowBytes), decoded.Width * 4);
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }

    public static void ClearAndDispose(WriteableBitmap bitmap)
    {
        try
        {
            using var frame = bitmap.Lock();
            var blank = new byte[frame.Size.Width * 4];
            for (int y = 0; y < frame.Size.Height; y++) Marshal.Copy(blank, 0, IntPtr.Add(frame.Address, y * frame.RowBytes), blank.Length);
        }
        finally { bitmap.Dispose(); }
    }
}
