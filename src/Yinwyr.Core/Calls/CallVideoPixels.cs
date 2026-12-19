namespace Yinwyr.Core.Calls;

// Small BT.601 conversions shared by camera, screen capture and VP8 previews.
// I420 keeps the encoder input compact; BGRA is what Avalonia renders.
public static class CallVideoPixels
{
    public static void BgraToI420(ReadOnlySpan<byte> bgra, int width, int height, Span<byte> i420)
    {
        if ((width & 1) != 0 || (height & 1) != 0 || width <= 0 || height <= 0)
            throw new ArgumentException("I420 video requires positive even dimensions.");
        int ySize = width * height;
        int uvWidth = width / 2;
        int uvHeight = height / 2;
        if (bgra.Length < ySize * 4 || i420.Length < ySize + ySize / 2)
            throw new ArgumentException("Video buffer is too small.");

        int uOffset = ySize;
        int vOffset = ySize + uvWidth * uvHeight;
        for (int y = 0; y < height; y++)
        {
            int row = y * width * 4;
            int yRow = y * width;
            for (int x = 0; x < width; x++)
            {
                int pixel = row + x * 4;
                int b = bgra[pixel];
                int g = bgra[pixel + 1];
                int r = bgra[pixel + 2];
                i420[yRow + x] = (byte)((66 * r + 129 * g + 25 * b + 128 >> 8) + 16);
            }
        }
        for (int y = 0; y < height; y += 2)
        {
            for (int x = 0; x < width; x += 2)
            {
                int b = 0, g = 0, r = 0;
                for (int dy = 0; dy < 2; dy++)
                {
                    for (int dx = 0; dx < 2; dx++)
                    {
                        int pixel = ((y + dy) * width + x + dx) * 4;
                        b += bgra[pixel];
                        g += bgra[pixel + 1];
                        r += bgra[pixel + 2];
                    }
                }
                b /= 4; g /= 4; r /= 4;
                int uv = (y / 2) * uvWidth + x / 2;
                i420[uOffset + uv] = (byte)(((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128);
                i420[vOffset + uv] = (byte)(((112 * r - 94 * g - 18 * b + 128) >> 8) + 128);
            }
        }
    }

    public static void I420ToBgra(ReadOnlySpan<byte> i420, int width, int height, Span<byte> bgra)
    {
        if ((width & 1) != 0 || (height & 1) != 0 || width <= 0 || height <= 0)
            throw new ArgumentException("I420 video requires positive even dimensions.");
        int ySize = width * height;
        int uvWidth = width / 2;
        int uOffset = ySize;
        int vOffset = ySize + uvWidth * (height / 2);
        if (i420.Length < ySize + ySize / 2 || bgra.Length < ySize * 4)
            throw new ArgumentException("Video buffer is too small.");

        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            for (int x = 0; x < width; x++)
            {
                int luma = i420[row + x] - 16;
                int uv = (y / 2) * uvWidth + x / 2;
                int u = i420[uOffset + uv] - 128;
                int v = i420[vOffset + uv] - 128;
                int r = Math.Clamp((298 * luma + 409 * v + 128) >> 8, 0, 255);
                int g = Math.Clamp((298 * luma - 100 * u - 208 * v + 128) >> 8, 0, 255);
                int b = Math.Clamp((298 * luma + 516 * u + 128) >> 8, 0, 255);
                int pixel = (row + x) * 4;
                bgra[pixel] = (byte)b;
                bgra[pixel + 1] = (byte)g;
                bgra[pixel + 2] = (byte)r;
                bgra[pixel + 3] = 255;
            }
        }
    }

    public static void BgrToBgra(ReadOnlySpan<byte> bgr, Span<byte> bgra)
    {
        int pixels = bgr.Length / 3;
        if (bgr.Length != pixels * 3 || bgra.Length < pixels * 4)
            throw new ArgumentException("Video buffer is too small.");
        for (int i = 0; i < pixels; i++)
        {
            int source = i * 3;
            int target = i * 4;
            bgra[target] = bgr[source];
            bgra[target + 1] = bgr[source + 1];
            bgra[target + 2] = bgr[source + 2];
            bgra[target + 3] = 255;
        }
    }
}