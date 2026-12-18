namespace Yinwyr.Core.Calls;

public static class CallAudioFormat
{
    public const int SampleRate = 48_000;
    public const int Channels = 2;
    public const int FrameSamples = SampleRate / 50 * Channels;
    public const int FrameBytes = FrameSamples * 2;
    public const uint FrameRtpUnits = SampleRate / 50;
}
