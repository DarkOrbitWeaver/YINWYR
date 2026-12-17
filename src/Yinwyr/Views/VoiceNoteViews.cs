using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Platform;

namespace Yinwyr.Views;

internal sealed class VoiceWaveform : Control, IDisposable
{
    private static readonly IBrush BarBrush = new SolidColorBrush(Color.Parse("#C5C5C5"));
    private byte[] peaks = [];

    public void SetPeaks(byte[] owned)
    {
        CryptographicOperations.ZeroMemory(peaks);
        peaks = owned;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (peaks.Length == 0 || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        double step = Bounds.Width / peaks.Length, width = Math.Min(4, step * 0.65);
        for (int i = 0; i < peaks.Length; i++)
        {
            double height = Math.Max(2, Bounds.Height * peaks[i] / 255.0);
            var rect = new Rect(i * step + (step - width) / 2, (Bounds.Height - height) / 2, width, height);
            context.DrawRectangle(BarBrush, null, rect, 2, 2);
        }
    }

    public void Dispose() => SetPeaks([]);
}

internal sealed class VoiceNoteRecordingView : UserControl, IDisposable
{
    private readonly VoiceWaveform waveform = new() { Height = 56 };
    private readonly TextBlock elapsed = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly TaskCompletionSource<bool> result = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<bool> Result => result.Task;

    public VoiceNoteRecordingView(VoiceNoteCaptureBuffer buffer, bool touchGesture)
    {
        var stop = new Button { Content = "Stop recording", HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 44 };
        stop.Classes.Add("primary");
        stop.Click += (_, _) => result.TrySetResult(true);
        var cancel = new Button { Content = "Discard recording", HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 44 };
        cancel.Classes.Add("secondary");
        cancel.Click += (_, _) => result.TrySetResult(false);
        Content = AccountHost.Page("Recording voice note", touchGesture
            ? "Release to stop. Slide left to cancel or up to lock. Recording stops after two minutes."
            : "Recording stops after two minutes.", waveform, elapsed, stop, cancel);
        void Update()
        {
            waveform.SetPeaks(buffer.Waveform());
            elapsed.Text = VoiceNoteReviewView.FormatDuration(buffer.Duration);
        }
        Update();
        timer.Tick += (_, _) => Update();
        timer.Start();
    }

    public void Dispose() { timer.Stop(); waveform.Dispose(); }
}

internal sealed class VoiceNoteReviewView : UserControl, IDisposable
{
    private readonly VoiceWaveform waveform = new() { Height = 56 };
    private readonly Button play = new() { Content = "Play", HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 44 };
    private readonly TextBlock error = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly TaskCompletionSource<bool> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? playbackStop;
    private Task? playback;
    private bool closing;

    public VoiceNoteReviewView(VoiceNotePcm note, bool draft)
    {
        waveform.SetPeaks(note.Waveform());
        play.Classes.Add("secondary");
        var finish = new Button { Content = draft ? "Use recording" : "Close", HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 44 };
        finish.Classes.Add("primary");
        finish.Click += (_, _) => result.TrySetResult(true);
        var cancel = new Button { Content = "Discard recording", IsVisible = draft, HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 44 };
        cancel.Classes.Add("secondary");
        cancel.Click += (_, _) => result.TrySetResult(false);
        Content = AccountHost.Page(draft ? "Review voice note" : "Voice note",
            FormatDuration(note.Duration), waveform, play, error, finish, cancel);
    }

    public async Task<bool> RunAsync(IVoiceNoteAudio audio, VoiceNotePcm note, CancellationToken ct)
    {
        play.Click += async (_, _) =>
        {
            if (closing) return;
            if (playbackStop is not null) { playbackStop.Cancel(); return; }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            playbackStop = stop;
            play.Content = "Stop playback";
            error.Text = "";
            error.IsVisible = false;
            try
            {
                playback = audio.PlayAsync(note, stop.Token);
                await playback;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                if (!closing) { error.Text = "Audio playback is unavailable."; error.IsVisible = true; }
            }
            finally { playback = null; playbackStop = null; play.Content = "Play"; }
        };
        try { return await result.Task.WaitAsync(ct); }
        finally
        {
            closing = true;
            playbackStop?.Cancel();
            if (playback is { } pending)
            {
                try { await pending; }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException) { }
            }
        }
    }

    internal static string FormatDuration(TimeSpan duration) => $"{(int)duration.TotalMinutes}:{duration.Seconds:00}";
    public void Dispose() => waveform.Dispose();
}
