using Yinwyr.Core.Calls;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class CallVideoTests
{
    [Fact]
    public void I420_Round_Trip_Preserves_Solid_Colour()
    {
        const int width = 32, height = 16;
        var bgra = new byte[width * height * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = 60;
            bgra[i + 1] = 120;
            bgra[i + 2] = 220;
            bgra[i + 3] = 255;
        }
        var i420 = new byte[width * height * 3 / 2];
        var output = new byte[bgra.Length];
        CallVideoPixels.BgraToI420(bgra, width, height, i420);
        CallVideoPixels.I420ToBgra(i420, width, height, output);
        for (int i = 0; i < output.Length; i += 4)
        {
            Assert.InRange(Math.Abs(output[i] - 60), 0, 3);
            Assert.InRange(Math.Abs(output[i + 1] - 120), 0, 3);
            Assert.InRange(Math.Abs(output[i + 2] - 220), 0, 3);
            Assert.Equal(255, output[i + 3]);
        }
    }

    [Fact]
    public void Bgr_Decode_Output_Becomes_Opaque_Bgra()
    {
        byte[] bgr = [10, 20, 30, 40, 50, 60];
        var bgra = new byte[8];
        CallVideoPixels.BgrToBgra(bgr, bgra);
        Assert.Equal(new byte[] { 10, 20, 30, 255, 40, 50, 60, 255 }, bgra);
    }

    [Fact]
    public void I420_Rejects_Odd_Dimensions()
    {
        Assert.Throws<ArgumentException>(() =>
            CallVideoPixels.BgraToI420(new byte[3 * 3 * 4], 3, 3, new byte[3 * 3 * 3 / 2]));
    }
}