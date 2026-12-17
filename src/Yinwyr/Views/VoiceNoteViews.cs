using System.Security.Cryptography;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Yinwyr.Controls;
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

internal enum VoiceRecordingAction { Pause, Resume, Stop, Discard }

internal sealed class VoiceNoteRecordingView : UserControl, IDisposable
{
    private readonly VoiceNoteCaptureBuffer buffer;
    private readonly VoiceWaveform waveform = new() { Height = 24 };
    private readonly TextBlock elapsed = new() { MinWidth = 42, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock hint = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly Button pause = VoiceNoteControls.Button(Icons.Pause, "Pause recording");
    private readonly Border indicator = new()
    {
        Width = 7, Height = 7, CornerRadius = new CornerRadius(4),
        Background = new SolidColorBrush(Color.Parse("#FF8383")), VerticalAlignment = VerticalAlignment.Center
    };
    private TaskCompletionSource<VoiceRecordingAction> action = NewAction();
    private bool paused;

    public Task<VoiceRecordingAction> NextAction => action.Task;
    private static TaskCompletionSource<VoiceRecordingAction> NewAction() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public VoiceNoteRecordingView(VoiceNoteCaptureBuffer buffer, bool touchGesture)
    {
        this.buffer = buffer;
        var stop = VoiceNoteControls.Button(Icons.Stop, "Stop recording");
        stop.Click += (_, _) => RequestStop();
        var cancel = VoiceNoteControls.Button(Icons.Trash, "Discard recording");
        cancel.Click += (_, _) => action.TrySetResult(VoiceRecordingAction.Discard);
        pause.Click += (_, _) => action.TrySetResult(paused ? VoiceRecordingAction.Resume : VoiceRecordingAction.Pause);
        AutomationProperties.SetName(indicator, "Recording");
        var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { indicator, elapsed } };
        var trailing = new StackPanel { Orientation = Orientation.Horizontal, Children = { pause, stop } };
        hint.Text = "Slide left to discard · Slide up to lock";
        hint.IsVisible = touchGesture;
        Content = new StackPanel
        {
            Children = { VoiceNoteControls.Row(cancel, waveform, status, trailing), hint }
        };
        void Update()
        {
            waveform.SetPeaks(buffer.Waveform());
            elapsed.Text = VoiceNoteReviewView.FormatDuration(buffer.Duration);
        }
        Update();
        timer.Tick += (_, _) => Update();
        timer.Start();
    }

    public void ShowHandsFree() => hint.IsVisible = false;

    public void RequestPause()
    {
        if (!paused) action.TrySetResult(VoiceRecordingAction.Pause);
    }

    public void RequestStop() => action.TrySetResult(VoiceRecordingAction.Stop);

    public void SetPaused(bool value)
    {
        paused = value;
        action = NewAction();
        VoiceNoteControls.SetAction(pause, value ? Icons.Mic : Icons.Pause, value ? "Resume recording" : "Pause recording");
        indicator.Background = value ? Brushes.Gray : new SolidColorBrush(Color.Parse("#FF8383"));
        AutomationProperties.SetName(indicator, value ? "Recording paused" : "Recording");
        waveform.SetPeaks(buffer.Waveform());
        elapsed.Text = value ? $"Paused · {VoiceNoteReviewView.FormatDuration(buffer.Duration)}" : VoiceNoteReviewView.FormatDuration(buffer.Duration);
        if (value) timer.Stop();
        else timer.Start();
    }

    public void Dispose() { timer.Stop(); waveform.Dispose(); }
}

internal sealed class VoiceNoteReviewView : UserControl, IDisposable
{
    private readonly VoiceWaveform waveform = new() { Height = 24 };
    private readonly Button play = VoiceNoteControls.Button(Icons.Play, "Play voice note");
    private readonly TextBlock error = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly TaskCompletionSource<bool> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? playbackStop;
    private Task? playback;
    private bool closing;

    internal void KeepDraft() => result.TrySetResult(true);

    public VoiceNoteReviewView(VoiceNotePcm note, bool draft)
    {
        waveform.SetPeaks(note.Waveform());
        var finish = VoiceNoteControls.Button(draft ? Icons.Check : Icons.Close, draft ? "Keep voice note draft" : "Close");
        finish.Click += (_, _) => result.TrySetResult(true);
        var duration = new TextBlock { Text = FormatDuration(note.Duration), VerticalAlignment = VerticalAlignment.Center };
        var trailing = new StackPanel { Orientation = Orientation.Horizontal, Children = { finish } };
        if (draft)
        {
            var cancel = VoiceNoteControls.Button(Icons.Trash, "Discard recording");
            cancel.Click += (_, _) => result.TrySetResult(false);
            trailing.Children.Insert(0, cancel);
        }
        var player = VoiceNoteControls.Row(play, waveform, duration, trailing);
        Content = draft ? new StackPanel { Children = { player, error } } : AccountHost.Page("Voice note", "", player, error);
    }

    public async Task<bool> RunAsync(IVoiceNoteAudio audio, VoiceNotePcm note, CancellationToken ct)
    {
        play.Click += async (_, _) =>
        {
            if (closing) return;
            if (playbackStop is not null) { playbackStop.Cancel(); return; }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            playbackStop = stop;
            VoiceNoteControls.SetAction(play, Icons.Stop, "Stop playback");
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
            finally { playback = null; playbackStop = null; VoiceNoteControls.SetAction(play, Icons.Play, "Play voice note"); }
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

internal static class VoiceNoteControls
{
    public static Button Button(string icon, string name)
    {
        var button = new Button { MinWidth = 44, MinHeight = 44, Padding = new Thickness(6) };
        button.Classes.Add("icon-btn");
        SetAction(button, icon, name);
        return button;
    }

    public static void SetAction(Button button, string icon, string name)
    {
        button.Content = Icons.Stroke(icon, 18, Brushes.White);
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
    }

    public static Grid Row(Control first, Control waveform, Control duration, Control last)
    {
        waveform.VerticalAlignment = VerticalAlignment.Center;
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 6,
            Children = { first, waveform, duration, last }
        };
        Grid.SetColumn(waveform, 1);
        Grid.SetColumn(duration, 2);
        Grid.SetColumn(last, 3);
        return row;
    }
}
