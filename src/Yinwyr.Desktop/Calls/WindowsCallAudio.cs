using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Yinwyr.Desktop.Calls;

// Continuous 48 kHz stereo audio for calls. Captured and played frames are
// 20 ms so the Opus RTP path has one fixed cadence on both sides.
internal sealed partial class WindowsCallAudio : IDisposable
{
    public const int SampleRate = 48_000;
    public const int Channels = 2;
    public const int FrameSamples = SampleRate / 50 * Channels;
    public const int FrameBytes = FrameSamples * 2;
    public const uint FrameRtpUnits = SampleRate / 50;
    private const int BufferCount = 4;
    private const int MaxQueuedFrames = 50;
    private const uint Mapper = uint.MaxValue;
    private const uint Done = 1;
    private const uint Prepared = 2;

    private readonly object playbackGate = new();
    private readonly Queue<short[]> playbackQueue = new();
    private readonly short[] partialFrame = new short[FrameSamples];
    private int partialCount;
    private CancellationTokenSource? stop;
    private Task? captureTask;
    private Task? playbackTask;
    private int started;
    private bool disposed;

    public event Action<short[]>? FrameCaptured;
    public event Action<Exception>? Failed;

    public async Task StartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Interlocked.Exchange(ref started, 1) != 0)
            throw new InvalidOperationException("Call audio is already running.");
        var cancellation = new CancellationTokenSource();
        stop = cancellation;
        var token = cancellation.Token;
        var captureReady = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var playbackReady = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        captureTask = Task.Run(() => CaptureLoop(token, captureReady));
        playbackTask = Task.Run(() => PlaybackLoop(token, playbackReady));

        try
        {
            await Task.WhenAll(captureReady.Task, playbackReady.Task).WaitAsync(TimeSpan.FromSeconds(5), ct)
                .ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            await StopAsync().ConfigureAwait(false);
            throw new IOException("An audio device did not open in time.", ex);
        }
        catch (OperationCanceledException)
        {
            await StopAsync().ConfigureAwait(false);
            throw;
        }
        Exception? failure = captureReady.Task.Result ?? playbackReady.Task.Result;
        if (failure is not null)
        {
            await StopAsync().ConfigureAwait(false);
            throw new IOException("A call audio device could not be opened.", failure);
        }
    }

    public void SetMuted(bool muted) => Muted = muted;
    public bool Muted { get; private set; }

    public void EnqueuePlayback(ReadOnlySpan<short> samples)
    {
        if (samples.IsEmpty) return;
        lock (playbackGate)
        {
            int offset = 0;
            if (partialCount > 0)
            {
                int take = Math.Min(FrameSamples - partialCount, samples.Length);
                samples[..take].CopyTo(partialFrame.AsSpan(partialCount));
                partialCount += take;
                offset += take;
                if (partialCount == FrameSamples)
                {
                    EnqueueFrameLocked(partialFrame);
                    partialCount = 0;
                }
            }
            while (offset + FrameSamples <= samples.Length)
            {
                EnqueueFrameLocked(samples.Slice(offset, FrameSamples));
                offset += FrameSamples;
            }
            if (offset < samples.Length)
            {
                int rest = samples.Length - offset;
                samples[offset..].CopyTo(partialFrame.AsSpan(0, rest));
                partialCount = rest;
            }
        }
    }

    private void EnqueueFrameLocked(ReadOnlySpan<short> frame)
    {
        if (playbackQueue.Count >= MaxQueuedFrames) playbackQueue.Dequeue();
        playbackQueue.Enqueue(frame.ToArray());
    }

    private unsafe void CaptureLoop(CancellationToken ct, TaskCompletionSource<Exception?> ready)
    {
        nint device = 0;
        var buffers = new WaveBuffer?[BufferCount];
        bool opened = false;
        try
        {
            var format = Format();
            Check(waveInOpen(out device, Mapper, &format, 0, 0, 0));
            opened = true;
            for (int i = 0; i < buffers.Length; i++)
            {
                buffers[i] = new WaveBuffer(FrameSamples);
                Check(waveInPrepareHeader(device, buffers[i]!.Header, (uint)sizeof(WaveHeader)));
                buffers[i]!.Prepared = true;
                Check(waveInAddBuffer(device, buffers[i]!.Header, (uint)sizeof(WaveHeader)));
            }
            Check(waveInStart(device));
            ready.TrySetResult(null);

            int next = 0;
            var progress = Stopwatch.StartNew();
            while (!ct.IsCancellationRequested)
            {
                WaveBuffer current = buffers[next]!;
                if ((Volatile.Read(ref current.Header->Flags) & Done) == 0)
                {
                    if (progress.Elapsed > TimeSpan.FromSeconds(5)) throw new IOException("The microphone stopped responding.");
                    ct.WaitHandle.WaitOne(5);
                    continue;
                }
                uint recorded = current.Header->Recorded;
                if (recorded > FrameBytes || (recorded & 1) != 0)
                    throw new IOException("The microphone returned invalid audio.");
                if (recorded > 0)
                {
                    short[] samples = new short[recorded / 2];
                    new ReadOnlySpan<short>((void*)current.Header->Data, samples.Length).CopyTo(samples);
                    if (Muted) Array.Clear(samples);
                    FrameCaptured?.Invoke(samples);
                }
                current.Header->Recorded = 0;
                current.Header->Flags &= ~Done;
                Check(waveInAddBuffer(device, current.Header, (uint)sizeof(WaveHeader)));
                next = (next + 1) % buffers.Length;
                progress.Restart();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { ready.TrySetResult(null); }
        catch (Exception ex)
        {
            if (!ready.TrySetResult(ex)) Failed?.Invoke(ex);
        }
        finally
        {
            if (opened)
            {
                waveInReset(device);
                foreach (WaveBuffer? buffer in buffers)
                    if (buffer?.Prepared == true) waveInUnprepareHeader(device, buffer.Header, (uint)sizeof(WaveHeader));
                if (waveInClose(device) != 0) Failed?.Invoke(new IOException("The microphone did not close cleanly."));
            }
            foreach (WaveBuffer? buffer in buffers) buffer?.Dispose();
        }
    }

    private unsafe void PlaybackLoop(CancellationToken ct, TaskCompletionSource<Exception?> ready)
    {
        nint device = 0;
        var buffers = new WaveBuffer?[BufferCount];
        bool opened = false;
        try
        {
            var format = Format();
            Check(waveOutOpen(out device, Mapper, &format, 0, 0, 0));
            opened = true;
            for (int i = 0; i < buffers.Length; i++)
            {
                buffers[i] = new WaveBuffer(FrameSamples);
                Check(waveOutPrepareHeader(device, buffers[i]!.Header, (uint)sizeof(WaveHeader)));
                buffers[i]!.Prepared = true;
                Check(waveOutWrite(device, buffers[i]!.Header, (uint)sizeof(WaveHeader)));
            }
            ready.TrySetResult(null);

            int next = 0;
            var progress = Stopwatch.StartNew();
            while (!ct.IsCancellationRequested)
            {
                WaveBuffer current = buffers[next]!;
                if ((Volatile.Read(ref current.Header->Flags) & Done) == 0)
                {
                    if (progress.Elapsed > TimeSpan.FromSeconds(5))
                        throw new IOException("Audio playback stopped responding.");
                    ct.WaitHandle.WaitOne(2);
                    continue;
                }
                short[] frame = DequeuePlayback() ?? new short[FrameSamples];
                frame.AsSpan().CopyTo(new Span<short>((void*)current.Header->Data, FrameSamples));
                current.Header->Flags &= ~Done;
                Check(waveOutWrite(device, current.Header, (uint)sizeof(WaveHeader)));
                next = (next + 1) % buffers.Length;
                progress.Restart();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { ready.TrySetResult(null); }
        catch (Exception ex)
        {
            if (!ready.TrySetResult(ex)) Failed?.Invoke(ex);
        }
        finally
        {
            if (opened)
            {
                waveOutReset(device);
                foreach (WaveBuffer? buffer in buffers)
                    if (buffer?.Prepared == true) waveOutUnprepareHeader(device, buffer.Header, (uint)sizeof(WaveHeader));
                if (waveOutClose(device) != 0) Failed?.Invoke(new IOException("The speaker did not close cleanly."));
            }
            foreach (WaveBuffer? buffer in buffers) buffer?.Dispose();
        }
    }

    private short[]? DequeuePlayback()
    {
        lock (playbackGate) return playbackQueue.Count == 0 ? null : playbackQueue.Dequeue();
    }

    public async Task StopAsync()
    {
        var cancellation = Interlocked.Exchange(ref stop, null);
        if (cancellation is null) return;
        cancellation.Cancel();
        Task capture = captureTask ?? Task.CompletedTask;
        Task playback = playbackTask ?? Task.CompletedTask;
        await Task.WhenAll(capture, playback).ConfigureAwait(false);
        cancellation.Dispose();
        captureTask = null;
        playbackTask = null;
        lock (playbackGate)
        {
            playbackQueue.Clear();
            Array.Clear(partialFrame);
            partialCount = 0;
        }
    }

    private static WaveFormat Format() => new()
    {
        Format = 1, Channels = Channels, SamplesPerSecond = SampleRate,
        BytesPerSecond = SampleRate * Channels * 2, BlockAlign = Channels * 2, BitsPerSample = 16
    };

    private static void Check(uint result)
    {
        if (result != 0) throw new IOException($"An audio device returned error {result}.");
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        StopAsync().GetAwaiter().GetResult();
    }

    private sealed unsafe class WaveBuffer : IDisposable
    {
        public WaveHeader* Header { get; private set; }
        public bool Prepared { get; set; }

        public WaveBuffer(int samples)
        {
            Header = (WaveHeader*)NativeMemory.AllocZeroed((nuint)sizeof(WaveHeader));
            if (Header is null) throw new OutOfMemoryException();
            Header->Data = (nint)NativeMemory.AllocZeroed((nuint)samples, 2);
            if (Header->Data == 0) { NativeMemory.Free(Header); throw new OutOfMemoryException(); }
            Header->Length = checked((uint)samples * 2);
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

    [LibraryImport("winmm.dll")] private static unsafe partial uint waveInOpen(out nint device, uint id, WaveFormat* format, nuint callback, nuint instance, uint flags);
    [LibraryImport("winmm.dll")] private static unsafe partial uint waveInPrepareHeader(nint device, WaveHeader* header, uint size);
    [LibraryImport("winmm.dll")] private static unsafe partial uint waveInAddBuffer(nint device, WaveHeader* header, uint size);
    [LibraryImport("winmm.dll")] private static unsafe partial uint waveInStart(nint device);
    [LibraryImport("winmm.dll")] private static unsafe partial uint waveInReset(nint device);
    [LibraryImport("winmm.dll")] private static unsafe partial uint waveInUnprepareHeader(nint device, WaveHeader* header, uint size);
    [LibraryImport("winmm.dll")] private static unsafe partial uint waveInClose(nint device);
    [LibraryImport("winmm.dll")] private static unsafe partial uint waveOutOpen(out nint device, uint id, WaveFormat* format, nuint callback, nuint instance, uint flags);
    [LibraryImport("winmm.dll")] private static unsafe partial uint waveOutPrepareHeader(nint device, WaveHeader* header, uint size);
    [LibraryImport("winmm.dll")] private static unsafe partial uint waveOutWrite(nint device, WaveHeader* header, uint size);
    [LibraryImport("winmm.dll")] private static unsafe partial uint waveOutReset(nint device);
    [LibraryImport("winmm.dll")] private static unsafe partial uint waveOutUnprepareHeader(nint device, WaveHeader* header, uint size);
    [LibraryImport("winmm.dll")] private static unsafe partial uint waveOutClose(nint device);
}
