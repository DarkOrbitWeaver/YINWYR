using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Yinwyr.Core.Messaging;

// Voice notes use one bounded, uncompressed format. Arbitrary media files never enter this decoder.
public sealed class VoiceNotePcm : IDisposable
{
    public const int SampleRate = 16_000;
    public const int MaxSeconds = 120;
    public const int MaxSamples = SampleRate * MaxSeconds;
    public const int HeaderBytes = 44;
    private short[]? samples;

    internal VoiceNotePcm(short[] samples) => this.samples = samples;

    public ReadOnlyMemory<short> Samples => samples ?? throw new ObjectDisposedException(nameof(VoiceNotePcm));
    public TimeSpan Duration => TimeSpan.FromSeconds((double)Samples.Length / SampleRate);

    public byte[] EncodeWave()
    {
        var source = Samples.Span;
        byte[] wave = new byte[HeaderBytes + source.Length * 2];
        "RIFF"u8.CopyTo(wave);
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(4), wave.Length - 8);
        "WAVEfmt "u8.CopyTo(wave.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wave.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wave.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(24), SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(28), SampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(wave.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(wave.AsSpan(34), 16);
        "data"u8.CopyTo(wave.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(40), source.Length * 2);
        for (int i = 0; i < source.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(wave.AsSpan(HeaderBytes + i * 2), source[i]);
        return wave;
    }

    public static VoiceNotePcm DecodeWave(ReadOnlySpan<byte> wave)
    {
        if (wave.Length < HeaderBytes + 2 || wave.Length > HeaderBytes + MaxSamples * 2 || (wave.Length - HeaderBytes) % 2 != 0 ||
            !wave[..4].SequenceEqual("RIFF"u8) || BinaryPrimitives.ReadInt32LittleEndian(wave[4..]) != wave.Length - 8 ||
            !wave.Slice(8, 8).SequenceEqual("WAVEfmt "u8) || BinaryPrimitives.ReadInt32LittleEndian(wave[16..]) != 16 ||
            BinaryPrimitives.ReadInt16LittleEndian(wave[20..]) != 1 || BinaryPrimitives.ReadInt16LittleEndian(wave[22..]) != 1 ||
            BinaryPrimitives.ReadInt32LittleEndian(wave[24..]) != SampleRate || BinaryPrimitives.ReadInt32LittleEndian(wave[28..]) != SampleRate * 2 ||
            BinaryPrimitives.ReadInt16LittleEndian(wave[32..]) != 2 || BinaryPrimitives.ReadInt16LittleEndian(wave[34..]) != 16 ||
            !wave.Slice(36, 4).SequenceEqual("data"u8) || BinaryPrimitives.ReadInt32LittleEndian(wave[40..]) != wave.Length - HeaderBytes)
            throw new InvalidDataException("This is not a supported voice note.");
        var samples = new short[(wave.Length - HeaderBytes) / 2];
        for (int i = 0; i < samples.Length; i++) samples[i] = BinaryPrimitives.ReadInt16LittleEndian(wave[(HeaderBytes + i * 2)..]);
        return new VoiceNotePcm(samples);
    }

    public byte[] Waveform(int bars = 64)
    {
        if (bars is < 1 or > 128) throw new ArgumentOutOfRangeException(nameof(bars));
        var source = Samples.Span;
        var result = new byte[bars];
        for (int bar = 0; bar < bars; bar++)
        {
            int start = bar * source.Length / bars, end = (bar + 1) * source.Length / bars;
            int peak = 0;
            for (int i = start; i < end; i++) peak = Math.Max(peak, Math.Abs((int)source[i]));
            result[bar] = (byte)(peak * 255 / 32768);
        }
        return result;
    }

    public void Dispose()
    {
        var owned = Interlocked.Exchange(ref samples, null);
        if (owned is not null) CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(owned.AsSpan()));
    }
}

public sealed class VoiceNoteCaptureBuffer : IDisposable
{
    private readonly object gate = new();
    private short[]? samples = new short[VoiceNotePcm.MaxSamples];
    private readonly byte[] peaks = new byte[VoiceNotePcm.MaxSeconds * 10];
    private int count;

    public TimeSpan Duration
    {
        get { lock (gate) return TimeSpan.FromSeconds((double)count / VoiceNotePcm.SampleRate); }
    }

    // The platform stops capture when the buffer is full. No samples are retained outside this buffer.
    public bool Append(ReadOnlySpan<short> input)
    {
        lock (gate)
        {
            var owned = samples ?? throw new ObjectDisposedException(nameof(VoiceNoteCaptureBuffer));
            int length = Math.Min(input.Length, owned.Length - count);
            input[..length].CopyTo(owned.AsSpan(count));
            for (int i = 0; i < length; i++)
            {
                int bucket = (count + i) / (VoiceNotePcm.SampleRate / 10);
                byte peak = (byte)(Math.Abs((int)input[i]) * 255 / 32768);
                if (peak > peaks[bucket]) peaks[bucket] = peak;
            }
            count += length;
            return count == owned.Length;
        }
    }

    public byte[] Waveform(int bars = 64)
    {
        if (bars is < 1 or > 128) throw new ArgumentOutOfRangeException(nameof(bars));
        lock (gate)
        {
            if (samples is null) throw new ObjectDisposedException(nameof(VoiceNoteCaptureBuffer));
            int buckets = (count + VoiceNotePcm.SampleRate / 10 - 1) / (VoiceNotePcm.SampleRate / 10);
            var result = new byte[bars];
            for (int i = 0; i < bars && buckets > 0; i++)
            {
                int start = i * buckets / bars, end = Math.Max(start + 1, (i + 1) * buckets / bars);
                for (int j = start; j < end; j++) result[i] = Math.Max(result[i], peaks[j]);
            }
            return result;
        }
    }

    public VoiceNotePcm Finish()
    {
        lock (gate)
        {
            var owned = samples ?? throw new ObjectDisposedException(nameof(VoiceNoteCaptureBuffer));
            if (count == 0) throw new InvalidOperationException("No audio was recorded.");
            var note = new VoiceNotePcm(owned.AsSpan(0, count).ToArray());
            Clear();
            return note;
        }
    }

    private void Clear()
    {
        if (samples is { } owned) CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(owned.AsSpan()));
        samples = null;
        CryptographicOperations.ZeroMemory(peaks);
        count = 0;
    }

    public void Dispose() { lock (gate) Clear(); }
}
