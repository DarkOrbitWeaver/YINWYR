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
    private static readonly IBrush BarBrush = Palette.Waveform;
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

internal enum VoiceRecordingAction { Pause, Resume, Send, Stop, Discard }

internal sealed class VoiceNoteRecordingView : UserControl, IDisposable
{
    private readonly VoiceNoteCaptureBuffer buffer;
    private readonly VoiceWaveform waveform = new() { Height = 24 };
    private readonly TextBlock elapsed = new() { MinWidth = 42, Foreground = Palette.Primary, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock hint = new() { FontSize = 11, Foreground = Palette.Secondary, TextWrapping = TextWrapping.Wrap };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Button pause = VoiceNoteControls.ActionButton(Icons.Pause, "Pause recording");
    private readonly Border indicator = new()
    {
        Width = 7, Height = 7, CornerRadius = new CornerRadius(4),
        Background = Palette.Recording, VerticalAlignment = VerticalAlignment.Center
    };
    private TaskCompletionSource<VoiceRecordingAction> action = NewAction();
    private bool paused;

    public Task<VoiceRecordingAction> NextAction => action.Task;
    private static TaskCompletionSource<VoiceRecordingAction> NewAction() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public VoiceNoteRecordingView(VoiceNoteCaptureBuffer buffer, bool touchGesture)
    {
        this.buffer = buffer;
        var send = VoiceNoteControls.ActionButton(Icons.Send, "Send voice note", primary: true);
        send.Click += (_, _) => action.TrySetResult(VoiceRecordingAction.Send);
        var cancel = VoiceNoteControls.ActionButton(Icons.Trash, "Discard recording", destructive: true);
        cancel.Click += (_, _) => action.TrySetResult(VoiceRecordingAction.Discard);
        pause.Click += (_, _) => action.TrySetResult(paused ? VoiceRecordingAction.Resume : VoiceRecordingAction.Pause);
        AutomationProperties.SetName(indicator, "Recording");
        var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { indicator, elapsed } };
        var trailing = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { pause, send } };
        hint.Text = "Slide left to discard · Slide up to lock";
        hint.IsVisible = touchGesture;
        Content = new StackPanel
        {
            Children = { VoiceNoteControls.Row(cancel, waveform, status, trailing), hint }
        };
        void Update()
        {
            waveform.SetPeaks(buffer.StreamingWaveform(64));
            string duration = VoiceNoteReviewView.FormatDuration(buffer.Duration);
            if (elapsed.Text != duration) elapsed.Text = duration;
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
        indicator.Background = value ? Brushes.Gray : Palette.Recording;
        AutomationProperties.SetName(indicator, value ? "Recording paused" : "Recording");
        waveform.SetPeaks(buffer.StreamingWaveform(64));
        elapsed.Text = value ? $"Paused · {VoiceNoteReviewView.FormatDuration(buffer.Duration)}" : VoiceNoteReviewView.FormatDuration(buffer.Duration);
        if (value) timer.Stop();
        else timer.Start();
    }

    public void Dispose() { timer.Stop(); waveform.Dispose(); }
}

internal sealed class VoiceNoteReviewView : UserControl, IDisposable
{
    private readonly VoiceWaveform waveform = new() { Height = 24 };
    private readonly Button play = VoiceNoteControls.ActionButton(Icons.Play, "Play voice note");
    private readonly TextBlock error = new() { FontSize = 12, Foreground = Palette.WarningText, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly TaskCompletionSource<bool> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? playbackStop;
    private Task? playback;
    private bool closing;

    internal void KeepDraft() => result.TrySetResult(true);

    public VoiceNoteReviewView(VoiceNotePcm note, bool draft)
    {
        waveform.SetPeaks(note.Waveform());
        var finish = draft
            ? VoiceNoteControls.ActionButton(Icons.Check, "Keep voice note draft", primary: true)
            : VoiceNoteControls.ActionButton(Icons.Close, "Close");
        finish.Click += (_, _) => result.TrySetResult(true);
        var duration = new TextBlock { Text = FormatDuration(note.Duration), Foreground = Palette.Primary, VerticalAlignment = VerticalAlignment.Center };
        Control first = play;
        if (draft)
        {
            var cancel = VoiceNoteControls.ActionButton(Icons.Trash, "Discard recording", destructive: true);
            cancel.Click += (_, _) => result.TrySetResult(false);
            first = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { cancel, play } };
        }
        var trailing = new StackPanel { Orientation = Orientation.Horizontal, Children = { finish } };
        var player = VoiceNoteControls.Row(first, waveform, duration, trailing);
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
    public static Button Button(string icon, string name, bool destructive = false) =>
        ActionButton(icon, name, destructive: destructive);

    public static Button ActionButton(string icon, string name, bool primary = false, bool destructive = false)
    {
        var button = new Button
        {
            Width = 44, Height = 44, MinWidth = 44, MinHeight = 44, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(22), HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        button.Classes.Add(primary ? "primary" : "icon-btn");
        SetAction(button, icon, name, primary, destructive);
        return button;
    }

    public static void SetAction(Button button, string icon, string name, bool primary = false, bool destructive = false)
    {
        IBrush color = primary ? Palette.Canvas : destructive ? Palette.ErrorText : Brushes.White;
        button.Content = Icons.Stroke(icon, 18, color);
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
