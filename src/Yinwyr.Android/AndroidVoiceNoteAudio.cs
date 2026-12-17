using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using global::Android.Content;
using global::Android.Media;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Platform;
using AudioEncoding = global::Android.Media.Encoding;

namespace Yinwyr.Android;

internal sealed class AndroidVoiceNoteAudio(MainActivity activity) : IVoiceNoteAudio
{
    private const int Frames = VoiceNotePcm.SampleRate / 10;
    private const int MaxDeviceBuffer = 256 * 1024;

    public Task<bool> RequestMicrophoneAccessAsync(CancellationToken ct) => activity.RequestMicrophoneAccessAsync(ct);

    public Task CaptureAsync(VoiceNoteCaptureBuffer buffer, CancellationToken stop) =>
        Task.Run(() => RunNative(() => Capture(buffer, stop)));

    public Task PlayAsync(VoiceNotePcm note, CancellationToken stop) =>
        Task.Run(() => RunNative(() => Play(note, stop)));

    private static void RunNative(Action action)
    {
        try { action(); }
        catch (Java.Lang.Exception ex) { throw new IOException("The audio device is unavailable.", ex); }
    }

    private static void Capture(VoiceNoteCaptureBuffer destination, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        int minimum = AudioRecord.GetMinBufferSize(VoiceNotePcm.SampleRate, ChannelIn.Mono, AudioEncoding.Pcm16bit);
        if (minimum <= 0 || minimum > MaxDeviceBuffer) throw new IOException("The microphone format is unavailable.");
        using var formatBuilder = new AudioFormat.Builder();
        formatBuilder.SetSampleRate(VoiceNotePcm.SampleRate);
        formatBuilder.SetEncoding(AudioEncoding.Pcm16bit);
        // AudioFormat uses the input channel mask for AudioRecord despite the binding's output enum.
        formatBuilder.SetChannelMask((ChannelOut)(int)ChannelIn.Mono);
        using var format = formatBuilder.Build() ?? throw new IOException("The microphone format is unavailable.");
        using var recordBuilder = new AudioRecord.Builder();
        recordBuilder.SetAudioSource(AudioSource.Mic);
        recordBuilder.SetAudioFormat(format);
        recordBuilder.SetBufferSizeInBytes(Math.Max(minimum, Frames * 8));
        using var recorder = recordBuilder.Build() ?? throw new IOException("The microphone could not be opened.");
        short[] samples = new short[Frames];
        bool started = false;
        try
        {
            if (recorder.State != global::Android.Media.State.Initialized) throw new IOException("The microphone could not be opened.");
            stop.ThrowIfCancellationRequested();
            recorder.StartRecording();
            started = true;
            if (recorder.RecordingState != RecordState.Recording) throw new IOException("The microphone could not start.");
            var progress = Stopwatch.StartNew();
            while (!stop.IsCancellationRequested)
            {
                int count = recorder.Read(samples, 0, samples.Length, (int)AudioRecordReadOptions.NonBlocking);
                if (count < 0 || count > samples.Length) throw new IOException("The microphone stopped responding.");
                if (count == 0)
                {
                    if (progress.Elapsed > TimeSpan.FromSeconds(5)) throw new IOException("The microphone stopped responding.");
                    stop.WaitHandle.WaitOne(10);
                    continue;
                }
                progress.Restart();
                if (destination.Append(samples.AsSpan(0, count))) break;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(samples.AsSpan()));
            try { if (started) recorder.Stop(); }
            finally { recorder.Release(); }
        }
    }

    private void Play(VoiceNotePcm note, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        int minimum = AudioTrack.GetMinBufferSize(VoiceNotePcm.SampleRate, ChannelOut.Mono, AudioEncoding.Pcm16bit);
        if (minimum <= 0 || minimum > MaxDeviceBuffer) throw new IOException("The playback format is unavailable.");
        var manager = activity.GetSystemService(Context.AudioService) as AudioManager
            ?? throw new IOException("The audio service is unavailable.");
        using var attributesBuilder = new AudioAttributes.Builder();
        attributesBuilder.SetUsage(AudioUsageKind.Media);
        attributesBuilder.SetContentType(AudioContentType.Speech);
        using var attributes = attributesBuilder.Build() ?? throw new IOException("Audio attributes are unavailable.");
        using var formatBuilder = new AudioFormat.Builder();
        formatBuilder.SetSampleRate(VoiceNotePcm.SampleRate);
        formatBuilder.SetEncoding(AudioEncoding.Pcm16bit);
        formatBuilder.SetChannelMask(ChannelOut.Mono);
        using var format = formatBuilder.Build() ?? throw new IOException("The playback format is unavailable.");
        using var focusLost = CancellationTokenSource.CreateLinkedTokenSource(stop);
        using var listener = new FocusListener(focusLost);
        using var focusBuilder = new AudioFocusRequestClass.Builder(AudioFocus.GainTransient);
        focusBuilder.SetAudioAttributes(attributes);
        focusBuilder.SetOnAudioFocusChangeListener(listener);
        using var focus = focusBuilder.Build() ?? throw new IOException("Audio focus is unavailable.");
        if (manager.RequestAudioFocus(focus) != AudioFocusRequest.Granted) throw new IOException("Audio focus is unavailable.");
        short[] chunk = new short[Frames];
        try
        {
            using var trackBuilder = new AudioTrack.Builder();
            trackBuilder.SetAudioAttributes(attributes);
            trackBuilder.SetAudioFormat(format);
            trackBuilder.SetTransferMode(AudioTrackMode.Stream);
            trackBuilder.SetBufferSizeInBytes(Math.Max(minimum, Frames * 8));
            using var track = trackBuilder.Build() ?? throw new IOException("Audio playback could not open.");
            bool playing = false;
            try
            {
                if (track.State != AudioTrackState.Initialized) throw new IOException("Audio playback could not open.");
                int threshold = Math.Min(track.BufferSizeInFrames, note.Samples.Length);
                if (threshold > 0 && track.SetStartThresholdInFrames(threshold) < 0)
                    throw new IOException("Audio playback could not start.");
                track.Play();
                playing = true;
                int written = 0;
                var progress = Stopwatch.StartNew();
                while (written < note.Samples.Length)
                {
                    focusLost.Token.ThrowIfCancellationRequested();
                    int length = Math.Min(chunk.Length, note.Samples.Length - written);
                    note.Samples.Span.Slice(written, length).CopyTo(chunk);
                    int count = track.Write(chunk, 0, length, WriteMode.NonBlocking);
                    if (count < 0 || count > length) throw new IOException("Audio playback stopped responding.");
                    if (count == 0)
                    {
                        if (progress.Elapsed > TimeSpan.FromSeconds(5)) throw new IOException("Audio playback stopped responding.");
                        focusLost.Token.WaitHandle.WaitOne(10);
                    }
                    else { written += count; progress.Restart(); }
                }
                while (unchecked((uint)track.PlaybackHeadPosition) < (uint)written)
                {
                    focusLost.Token.ThrowIfCancellationRequested();
                    if (progress.Elapsed > TimeSpan.FromSeconds(5)) throw new IOException("Audio playback stopped responding.");
                    focusLost.Token.WaitHandle.WaitOne(10);
                }
            }
            finally
            {
                try { if (playing) { track.Pause(); track.Flush(); } }
                finally { track.Release(); }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(chunk.AsSpan()));
            manager.AbandonAudioFocusRequest(focus);
        }
    }

    private sealed class FocusListener(CancellationTokenSource lost) : Java.Lang.Object, AudioManager.IOnAudioFocusChangeListener
    {
        public void OnAudioFocusChange(AudioFocus change)
        {
            if (change is AudioFocus.Loss or AudioFocus.LossTransient or AudioFocus.LossTransientCanDuck)
            {
                try { lost.Cancel(); }
                catch (ObjectDisposedException) { } // A focus callback can arrive after abandonment.
            }
        }
    }
}
