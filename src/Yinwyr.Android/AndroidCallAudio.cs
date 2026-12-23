using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Android.Content;
using Android.Media;
using Yinwyr.Core.Calls;
using Yinwyr.Core.Platform;
using AudioEncoding = Android.Media.Encoding;

namespace Yinwyr.Android;

internal sealed class AndroidCallAudio(MainActivity activity) : ICallAudio
{
    private const int SamplesPerChannel = CallAudioFormat.SampleRate / 50;
    private const int MaxDeviceBuffer = 512 * 1024;
    private readonly CallAudioPlaybackQueue playback = new();
    private CancellationTokenSource? stop;
    private Task? captureTask;
    private Task? playbackTask;
    private int started;
    private int muted;
    private int foregroundStarted;
    private bool disposed;

    public event Action<short[]>? FrameCaptured;
    public event Action<Exception>? Failed;

    public bool Muted => Volatile.Read(ref muted) != 0;
    public void SetMuted(bool value)
    {
        Volatile.Write(ref muted, value ? 1 : 0);
        if (Volatile.Read(ref foregroundStarted) != 0)
            activity.UpdateCallNotificationMuted(value);
    }
    public void EnqueuePlayback(ReadOnlySpan<short> samples) => playback.Enqueue(samples);

    public void ClearPlayback() => playback.Clear();

    public async Task StartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Interlocked.Exchange(ref started, 1) != 0)
            throw new InvalidOperationException("Call audio is already running.");
        if (!await activity.RequestMicrophoneAccessAsync(ct).ConfigureAwait(false))
            throw new IOException("Microphone permission is required for calls.");

        await activity.StartCallForegroundServiceAsync(ct).ConfigureAwait(false);
        Interlocked.Exchange(ref foregroundStarted, 1);
        activity.UpdateCallNotificationMuted(Muted);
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

    private void CaptureLoop(CancellationToken ct, TaskCompletionSource<Exception?> ready)
    {
        AudioRecord? recorder = null;
        bool recording = false;
        short[]? mono = null;
        try
        {
            int minimum = AudioRecord.GetMinBufferSize(CallAudioFormat.SampleRate, ChannelIn.Mono, AudioEncoding.Pcm16bit);
            if (minimum <= 0 || minimum > MaxDeviceBuffer) throw new IOException("The microphone format is unavailable.");
            using var formatBuilder = new AudioFormat.Builder();
            formatBuilder.SetSampleRate(CallAudioFormat.SampleRate);
            formatBuilder.SetEncoding(AudioEncoding.Pcm16bit);
            // AudioFormat uses the input channel mask for AudioRecord despite the binding's output enum.
            formatBuilder.SetChannelMask((ChannelOut)(int)ChannelIn.Mono);
            using var format = formatBuilder.Build() ?? throw new IOException("The microphone format is unavailable.");
            using var recordBuilder = new AudioRecord.Builder();
            recordBuilder.SetAudioSource(AudioSource.VoiceCommunication);
            recordBuilder.SetAudioFormat(format);
            recordBuilder.SetBufferSizeInBytes(Math.Max(minimum, SamplesPerChannel * 2 * 4));
            recorder = recordBuilder.Build() ?? throw new IOException("The microphone could not be opened.");
            if (recorder.State != global::Android.Media.State.Initialized) throw new IOException("The microphone could not be opened.");
            ct.ThrowIfCancellationRequested();
            recorder.StartRecording();
            recording = true;
            if (recorder.RecordingState != RecordState.Recording) throw new IOException("The microphone could not start.");
            ready.TrySetResult(null);

            mono = new short[SamplesPerChannel];
            var progress = Stopwatch.StartNew();
            int filled = 0;
            while (!ct.IsCancellationRequested)
            {
                int count = recorder.Read(mono, filled, mono.Length - filled, (int)AudioRecordReadOptions.NonBlocking);
                if (count < 0 || count > mono.Length - filled) throw new IOException("The microphone stopped responding.");
                if (count == 0)
                {
                    if (progress.Elapsed > TimeSpan.FromSeconds(5)) throw new IOException("The microphone stopped responding.");
                    ct.WaitHandle.WaitOne(4);
                    continue;
                }
                progress.Restart();
                filled += count;
                if (filled < mono.Length) continue;
                short[] frame = new short[CallAudioFormat.FrameSamples];
                bool mutedNow = Muted;
                for (int i = 0; i < SamplesPerChannel; i++)
                {
                    short sample = mutedNow ? (short)0 : mono[i];
                    frame[i * 2] = sample;
                    frame[i * 2 + 1] = sample;
                }
                FrameCaptured?.Invoke(frame);
                filled = 0;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { ready.TrySetResult(null); }
        catch (Exception ex)
        {
            if (!ready.TrySetResult(ex)) Failed?.Invoke(ex);
        }
        finally
        {
            if (mono is not null) CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(mono.AsSpan()));
            try { if (recording) recorder?.Stop(); }
            catch (Java.Lang.Exception) { }
            finally { recorder?.Release(); }
        }
    }

    private void PlaybackLoop(CancellationToken ct, TaskCompletionSource<Exception?> ready)
    {
        AudioTrack? track = null;
        AudioManager? manager = null;
        AudioFocusRequestClass? focus = null;
        using var focusLost = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var listener = new FocusListener(focusLost);
        short[]? frame = null;
        bool playing = false;
        try
        {
            int minimum = AudioTrack.GetMinBufferSize(CallAudioFormat.SampleRate, ChannelOut.Stereo, AudioEncoding.Pcm16bit);
            if (minimum <= 0 || minimum > MaxDeviceBuffer) throw new IOException("The playback format is unavailable.");
            manager = activity.GetSystemService(Context.AudioService) as AudioManager
                ?? throw new IOException("The audio service is unavailable.");
            using var attributesBuilder = new AudioAttributes.Builder();
            attributesBuilder.SetUsage(AudioUsageKind.VoiceCommunication);
            attributesBuilder.SetContentType(AudioContentType.Speech);
            using var attributes = attributesBuilder.Build() ?? throw new IOException("Audio attributes are unavailable.");
            using var focusBuilder = new AudioFocusRequestClass.Builder(AudioFocus.GainTransient);
            focusBuilder.SetAudioAttributes(attributes);
            focusBuilder.SetOnAudioFocusChangeListener(listener);
            focus = focusBuilder.Build() ?? throw new IOException("Audio focus is unavailable.");
            if (manager.RequestAudioFocus(focus) != AudioFocusRequest.Granted)
                throw new IOException("Audio focus is unavailable.");

            using var formatBuilder = new AudioFormat.Builder();
            formatBuilder.SetSampleRate(CallAudioFormat.SampleRate);
            formatBuilder.SetEncoding(AudioEncoding.Pcm16bit);
            formatBuilder.SetChannelMask(ChannelOut.Stereo);
            using var format = formatBuilder.Build() ?? throw new IOException("The playback format is unavailable.");
            using var trackBuilder = new AudioTrack.Builder();
            trackBuilder.SetAudioAttributes(attributes);
            trackBuilder.SetAudioFormat(format);
            trackBuilder.SetTransferMode(AudioTrackMode.Stream);
            trackBuilder.SetBufferSizeInBytes(Math.Max(minimum, CallAudioFormat.FrameBytes * 4));
            track = trackBuilder.Build() ?? throw new IOException("Audio playback could not open.");
            if (track.State != AudioTrackState.Initialized) throw new IOException("Audio playback could not open.");
            track.Play();
            playing = true;
            ready.TrySetResult(null);

            frame = new short[CallAudioFormat.FrameSamples];
            var progress = Stopwatch.StartNew();
            while (!focusLost.Token.IsCancellationRequested)
            {
                if (!playback.TryDequeue(frame)) Array.Clear(frame);
                int written = 0;
                while (written < frame.Length)
                {
                    focusLost.Token.ThrowIfCancellationRequested();
                    int count = track.Write(frame, written, frame.Length - written, WriteMode.NonBlocking);
                    if (count < 0 || count > frame.Length - written) throw new IOException("Audio playback stopped responding.");
                    if (count == 0)
                    {
                        if (progress.Elapsed > TimeSpan.FromSeconds(5)) throw new IOException("Audio playback stopped responding.");
                        focusLost.Token.WaitHandle.WaitOne(2);
                    }
                    else { written += count; progress.Restart(); }
                }
            }
            if (!ct.IsCancellationRequested) throw new IOException("Audio focus was interrupted.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { ready.TrySetResult(null); }
        catch (Exception ex)
        {
            if (!ready.TrySetResult(ex)) Failed?.Invoke(ex);
        }
        finally
        {
            if (frame is not null) CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(frame.AsSpan()));
            try { if (playing) { track?.Pause(); track?.Flush(); } }
            catch (Java.Lang.Exception) { }
            finally
            {
                track?.Release();
                if (manager is not null && focus is not null) manager.AbandonAudioFocusRequest(focus);
            }
        }
    }

    public async Task StopAsync()
    {
        var cancellation = Interlocked.Exchange(ref stop, null);
        if (cancellation is not null)
        {
            cancellation.Cancel();
            try
            {
                Task loops = Task.WhenAll(captureTask ?? Task.CompletedTask, playbackTask ?? Task.CompletedTask);
                await loops.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (TimeoutException) { }
            catch (IOException) { }
            catch (Java.Lang.Exception) { }
            finally
            {
                cancellation.Dispose();
                captureTask = null;
                playbackTask = null;
            }
        }
        playback.Clear();
        if (Interlocked.Exchange(ref foregroundStarted, 0) != 0)
        {
            try { await activity.StopCallForegroundServiceAsync().ConfigureAwait(false); }
            catch (Java.Lang.Exception) { }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        StopAsync().GetAwaiter().GetResult();
    }

    private sealed class FocusListener(CancellationTokenSource lost) : Java.Lang.Object, AudioManager.IOnAudioFocusChangeListener
    {
        public void OnAudioFocusChange(AudioFocus change)
        {
            // A short sound from another app, such as a navigation prompt, may play over the call.
            if (change is AudioFocus.Loss or AudioFocus.LossTransient)
            {
                try { lost.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }
    }
}
