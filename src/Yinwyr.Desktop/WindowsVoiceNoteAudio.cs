using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Platform;

namespace Yinwyr.Desktop;

internal sealed unsafe partial class WindowsVoiceNoteAudio : IVoiceNoteAudio
{
    private const uint Mapper = uint.MaxValue;
    private const uint Done = 1;
    private const int CaptureFrames = VoiceNotePcm.SampleRate / 10;

    // Windows applies its desktop microphone privacy settings when the device opens.
    public Task<bool> RequestMicrophoneAccessAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(true);
    }

    public Task CaptureAsync(VoiceNoteCaptureBuffer buffer, CancellationToken stop) =>
        Task.Run(() => Capture(buffer, stop));

    public Task PlayAsync(VoiceNotePcm note, CancellationToken stop) =>
        Task.Run(() => Play(note, stop));

    private static void Capture(VoiceNoteCaptureBuffer destination, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var format = PcmFormat();
        Check(waveInOpen(out nint device, Mapper, &format, 0, 0, 0));
        var buffers = new WaveBuffer?[4];
        try
        {
            for (int i = 0; i < buffers.Length; i++)
            {
                buffers[i] = new WaveBuffer(CaptureFrames);
                Check(waveInPrepareHeader(device, buffers[i]!.Header, (uint)sizeof(WaveHeader)));
                buffers[i]!.Prepared = true;
                Check(waveInAddBuffer(device, buffers[i]!.Header, (uint)sizeof(WaveHeader)));
            }
            stop.ThrowIfCancellationRequested();
            Check(waveInStart(device));
            int next = 0;
            var progress = Stopwatch.StartNew();
            while (!stop.IsCancellationRequested)
            {
                var current = buffers[next]!;
                if ((Volatile.Read(ref current.Header->Flags) & Done) == 0)
                {
                    if (progress.Elapsed > TimeSpan.FromSeconds(5)) throw new IOException("The microphone stopped responding.");
                    stop.WaitHandle.WaitOne(10);
                    continue;
                }
                if (AppendRecorded(current, destination)) return;
                current.Header->Recorded = 0;
                Check(waveInAddBuffer(device, current.Header, (uint)sizeof(WaveHeader)));
                next = (next + 1) % buffers.Length;
                progress.Restart();
            }
            // Reset returns the partially filled buffers in capture order.
            Check(waveInReset(device));
            for (int i = 0; i < buffers.Length; i++)
                if (AppendRecorded(buffers[(next + i) % buffers.Length]!, destination)) break;
        }
        finally
        {
            waveInReset(device);
            foreach (var buffer in buffers)
                if (buffer?.Prepared == true) waveInUnprepareHeader(device, buffer.Header, (uint)sizeof(WaveHeader));
            if (Closed(waveInClose(device)))
                foreach (var buffer in buffers) buffer?.Dispose();
        }
    }

    private static bool AppendRecorded(WaveBuffer buffer, VoiceNoteCaptureBuffer destination)
    {
        uint bytes = buffer.Header->Recorded;
        if (bytes > buffer.Header->Length || (bytes & 1) != 0) throw new IOException("The microphone returned invalid audio.");
        return destination.Append(new ReadOnlySpan<short>((void*)buffer.Header->Data, (int)bytes / 2));
    }

    private static void Play(VoiceNotePcm note, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var format = PcmFormat();
        Check(waveOutOpen(out nint device, Mapper, &format, 0, 0, 0));
        WaveBuffer? buffer = null;
        try
        {
            buffer = new WaveBuffer(note.Samples.Length);
            note.Samples.Span.CopyTo(new Span<short>((void*)buffer.Header->Data, note.Samples.Length));
            Check(waveOutPrepareHeader(device, buffer.Header, (uint)sizeof(WaveHeader)));
            buffer.Prepared = true;
            Check(waveOutWrite(device, buffer.Header, (uint)sizeof(WaveHeader)));
            var timeout = Stopwatch.StartNew();
            while ((Volatile.Read(ref buffer.Header->Flags) & Done) == 0)
            {
                if (stop.WaitHandle.WaitOne(10)) stop.ThrowIfCancellationRequested();
                if (timeout.Elapsed > note.Duration + TimeSpan.FromSeconds(5)) throw new IOException("Audio playback stopped responding.");
            }
        }
        finally
        {
            waveOutReset(device);
            if (buffer?.Prepared == true) waveOutUnprepareHeader(device, buffer.Header, (uint)sizeof(WaveHeader));
            if (Closed(waveOutClose(device))) buffer?.Dispose();
        }
    }

    private static WaveFormat PcmFormat() => new()
    {
        Format = 1, Channels = 1, SamplesPerSecond = VoiceNotePcm.SampleRate,
        BytesPerSecond = VoiceNotePcm.SampleRate * 2, BlockAlign = 2, BitsPerSample = 16
    };

    // A headset pulled out mid-use can fail to close. Its driver may still touch the buffers, so they are
    // left allocated until the app exits instead of being cleared and freed under it.
    private static bool Closed(uint result)
    {
        if (result == 0) return true;
        Trace.TraceWarning($"An audio device did not close ({result}).");
        return false;
    }

    private static void Check(uint result)
    {
        if (result != 0) throw new IOException($"The audio device returned error {result}.");
    }

    private sealed class WaveBuffer : IDisposable
    {
        public WaveHeader* Header { get; private set; }
        public bool Prepared { get; set; }

        public WaveBuffer(int frames)
        {
            Header = (WaveHeader*)NativeMemory.AllocZeroed((nuint)sizeof(WaveHeader));
            if (Header is null) throw new OutOfMemoryException();
            Header->Data = (nint)NativeMemory.AllocZeroed((nuint)frames, 2);
            if (Header->Data == 0) { NativeMemory.Free(Header); throw new OutOfMemoryException(); }
            Header->Length = checked((uint)frames * 2);
        }

        public void Dispose()
        {
            if (Header is null) return;
            CryptographicOperations.ZeroMemory(new Span<byte>((void*)Header->Data, (int)Header->Length));
            NativeMemory.Free((void*)Header->Data);
            NativeMemory.Free(Header);
            Header = null;
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        public ushort Format, Channels;
        public uint SamplesPerSecond, BytesPerSecond;
        public ushort BlockAlign, BitsPerSample, Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        public nint Data;
        public uint Length, Recorded;
        public nuint User;
        public uint Flags, Loops;
        public nint Next;
        public nuint Reserved;
    }

    [LibraryImport("winmm.dll")] private static partial uint waveInOpen(out nint device, uint id, WaveFormat* format, nuint callback, nuint instance, uint flags);
    [LibraryImport("winmm.dll")] private static partial uint waveInPrepareHeader(nint device, WaveHeader* header, uint size);
    [LibraryImport("winmm.dll")] private static partial uint waveInAddBuffer(nint device, WaveHeader* header, uint size);
    [LibraryImport("winmm.dll")] private static partial uint waveInStart(nint device);
    [LibraryImport("winmm.dll")] private static partial uint waveInReset(nint device);
    [LibraryImport("winmm.dll")] private static partial uint waveInUnprepareHeader(nint device, WaveHeader* header, uint size);
    [LibraryImport("winmm.dll")] private static partial uint waveInClose(nint device);
    [LibraryImport("winmm.dll")] private static partial uint waveOutOpen(out nint device, uint id, WaveFormat* format, nuint callback, nuint instance, uint flags);
    [LibraryImport("winmm.dll")] private static partial uint waveOutPrepareHeader(nint device, WaveHeader* header, uint size);
    [LibraryImport("winmm.dll")] private static partial uint waveOutWrite(nint device, WaveHeader* header, uint size);
    [LibraryImport("winmm.dll")] private static partial uint waveOutReset(nint device);
    [LibraryImport("winmm.dll")] private static partial uint waveOutUnprepareHeader(nint device, WaveHeader* header, uint size);
    [LibraryImport("winmm.dll")] private static partial uint waveOutClose(nint device);
}
