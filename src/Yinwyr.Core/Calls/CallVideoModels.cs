namespace Yinwyr.Core.Calls;

public enum CallVideoFrameKind
{
    LocalPreview = 1,
    RemoteCamera = 2,
    RemoteScreen = 3,
}

// Decoded frames are ready for direct display as BGRA32. The byte array is owned by the frame.
public sealed record CallVideoFrame(CallVideoFrameKind Kind, int Width, int Height, byte[] BgraPixels);