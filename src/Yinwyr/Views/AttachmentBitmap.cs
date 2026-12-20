using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Yinwyr.Views;

internal static class AttachmentBitmap
{
    private static readonly byte[] Blank = new byte[64 * 1024];

    public static WriteableBitmap Create(DecodedAttachmentImage decoded)
    {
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
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }

    public static void ClearAndDispose(WriteableBitmap bitmap)
    {
        try
        {
            using var frame = bitmap.Lock();
            int length = checked((frame.Size.Height - 1) * frame.RowBytes + frame.Size.Width * 4);
            for (int offset = 0; offset < length; offset += Blank.Length)
                Marshal.Copy(Blank, 0, IntPtr.Add(frame.Address, offset), Math.Min(Blank.Length, length - offset));
        }
        finally { bitmap.Dispose(); }
    }
}
