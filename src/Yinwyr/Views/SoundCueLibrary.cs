using System.Buffers.Binary;

namespace Yinwyr.Views;

public enum SoundCue
{
    Message = 0,
    IncomingRing = 1,
    OutgoingRing = 2,
    CallConnected = 3,
    CallEnded = 4
}

// Generates tiny, warm, conservative-gain 22.05 kHz 16-bit mono PCM WAV cues in memory.
// Zero third-party audio dependencies, zero harsh clipping, and gentle fade envelopes
// so high-volume headphones stay comfortable (per YINWYR Blueprint sound policy).
public static class SoundCueLibrary
{
    private const int SampleRate = 22_050;
    private static readonly Lazy<byte[]> MessageWav = new(BuildMessage);
    private static readonly Lazy<byte[]> IncomingRingWav = new(BuildIncomingRing);
    private static readonly Lazy<byte[]> OutgoingRingWav = new(BuildOutgoingRing);
    private static readonly Lazy<byte[]> CallConnectedWav = new(BuildCallConnected);
    private static readonly Lazy<byte[]> CallEndedWav = new(BuildCallEnded);

    public static byte[] GetWav(SoundCue cue) => cue switch
    {
        SoundCue.Message => MessageWav.Value,
        SoundCue.IncomingRing => IncomingRingWav.Value,
        SoundCue.OutgoingRing => OutgoingRingWav.Value,
        SoundCue.CallConnected => CallConnectedWav.Value,
        SoundCue.CallEnded => CallEndedWav.Value,
        _ => MessageWav.Value
    };

    private static byte[] BuildMessage()
    {
        // Soft single warm bell tone (E5 + subtle octave overtone), 260 ms, conservative -13 dBFS peak.
        int count = (int)(SampleRate * 0.26);
        float[] pcm = new float[count];
        AddTone(pcm, 0.0, 0.24, 659.25, 0.19, overtone: 0.04, decay: 11.0);
        return EncodeWav(pcm);
    }

    private static byte[] BuildIncomingRing()
    {
        // Calm double-pulse harmonic interval (A4+E5) followed by quiet rest, 2.4 s loopable.
        int count = (int)(SampleRate * 2.40);
        float[] pcm = new float[count];
        AddTone(pcm, 0.00, 0.34, 440.00, 0.14, overtone: 0.025, decay: 3.5);
        AddTone(pcm, 0.00, 0.34, 659.25, 0.09, overtone: 0.0, decay: 4.5);
        AddTone(pcm, 0.44, 0.38, 440.00, 0.14, overtone: 0.025, decay: 3.5);
        AddTone(pcm, 0.44, 0.38, 659.25, 0.09, overtone: 0.0, decay: 4.5);
        return EncodeWav(pcm);
    }

    private static byte[] BuildOutgoingRing()
    {
        // Subtle distant single ringback pulse (392 Hz), 2.2 s loopable.
        int count = (int)(SampleRate * 2.20);
        float[] pcm = new float[count];
        AddTone(pcm, 0.00, 0.55, 392.00, 0.09, overtone: 0.015, decay: 2.0);
        return EncodeWav(pcm);
    }

    private static byte[] BuildCallConnected()
    {
        // Gentle rising two-note interval (C5 -> E5), 260 ms.
        int count = (int)(SampleRate * 0.26);
        float[] pcm = new float[count];
        AddTone(pcm, 0.00, 0.13, 523.25, 0.14, overtone: 0.02, decay: 9.0);
        AddTone(pcm, 0.09, 0.16, 659.25, 0.14, overtone: 0.02, decay: 10.0);
        return EncodeWav(pcm);
    }

    private static byte[] BuildCallEnded()
    {
        // Gentle falling two-note interval (E5 -> B4), 280 ms.
        int count = (int)(SampleRate * 0.28);
        float[] pcm = new float[count];
        AddTone(pcm, 0.00, 0.13, 659.25, 0.13, overtone: 0.015, decay: 9.0);
        AddTone(pcm, 0.10, 0.17, 493.88, 0.12, overtone: 0.01, decay: 9.5);
        return EncodeWav(pcm);
    }

    private static void AddTone(float[] pcm, double startSec, double durationSec, double freqHz,
        double gain, double overtone, double decay)
    {
        int start = Math.Max(0, (int)(startSec * SampleRate));
        int len = (int)(durationSec * SampleRate);
        int end = Math.Min(pcm.Length, start + len);
        int attack = Math.Max(1, (int)(0.012 * SampleRate));
        int release = Math.Max(1, (int)(0.030 * SampleRate));
        for (int i = start; i < end; i++)
        {
            int local = i - start;
            double t = (double)local / SampleRate;
            double env = Math.Exp(-decay * t);
            if (local < attack) env *= 0.5 - 0.5 * Math.Cos(Math.PI * local / attack);
            int tail = end - i;
            if (tail < release) env *= 0.5 - 0.5 * Math.Cos(Math.PI * tail / release);
            double wave = Math.Sin(2.0 * Math.PI * freqHz * t);
            if (overtone > 0.0) wave += overtone / gain * Math.Sin(4.0 * Math.PI * freqHz * t);
            pcm[i] = Math.Clamp(pcm[i] + (float)(gain * env * wave), -0.85f, 0.85f);
        }
    }

    private static byte[] EncodeWav(float[] pcm)
    {
        int dataBytes = pcm.Length * 2;
        byte[] wav = new byte[44 + dataBytes];
        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), 36 + dataBytes);
        "WAVE"u8.CopyTo(wav.AsSpan(8, 4));
        "fmt "u8.CopyTo(wav.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20, 2), 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22, 2), 1); // Mono
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), SampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32, 2), 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), 16);
        "data"u8.CopyTo(wav.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), dataBytes);
        for (int i = 0; i < pcm.Length; i++)
        {
            short sample = (short)Math.Clamp((int)Math.Round(pcm[i] * short.MaxValue), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + i * 2, 2), sample);
        }
        return wav;
    }
}
