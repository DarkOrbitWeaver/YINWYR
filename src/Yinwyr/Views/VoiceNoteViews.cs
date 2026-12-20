using System.Diagnostics;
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
        Normalize(owned);
        peaks = owned;
        InvalidateVisual();
    }

    internal static void Normalize(byte[] values)
    {
        byte strongest = 0;
        for (int i = 0; i < values.Length; i++) strongest = Math.Max(strongest, values[i]);
        if (strongest == 0 || strongest >= 190) return;
        for (int i = 0; i < values.Length; i++)
            values[i] = (byte)Math.Min(255, values[i] * 225 / strongest);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (peaks.Length == 0 || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        double step = Bounds.Width / peaks.Length, width = Math.Max(2, Math.Min(4, step * 0.62));
        for (int i = 0; i < peaks.Length; i++)
        {
            double height = Math.Max(2, Bounds.Height * peaks[i] / 255.0);
            var rect = new Rect(i * step + (step - width) / 2, (Bounds.Height - height) / 2, width, height);
            context.DrawRectangle(BarBrush, null, rect, 2, 2);
        }
    }

    public void Dispose() => SetPeaks([]);
}

internal sealed class VoiceMessageWaveform : Control
{
    // Quiet, pre-decode silhouette so a voice note never renders as a flat line.
    private static readonly byte[] PendingPeaks =
    [
        88, 132, 104, 168, 126, 204, 150, 112, 184, 142,
        218, 178, 124, 196, 154, 104, 172, 136, 214, 182,
        120, 162, 198, 148, 228, 170, 112, 150, 188, 126,
        166, 138, 100, 132, 90, 76
    ];
    private byte[] peaks = [];
    private double progress;

    public void SetPeaks(byte[] owned)
    {
        if (owned.Length > 0) VoiceWaveform.Normalize(owned);
        peaks = owned;
        InvalidateVisual();
    }

    public void SetProgress(double value)
    {
        value = Math.Clamp(value, 0, 1);
        if (Math.Abs(progress - value) < 0.002) return;
        progress = value;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;
        bool measured = peaks.Length > 0;
        var bars = measured ? peaks : PendingPeaks;
        double step = Bounds.Width / bars.Length;
        double width = Math.Max(2, Math.Min(4, step * 0.6));
        for (int i = 0; i < bars.Length; i++)
        {
            double height = Math.Max(3, (Bounds.Height - 4) * bars[i] / 255.0);
            var rect = new Rect(i * step + (step - width) / 2, (Bounds.Height - height) / 2, width, height);
            bool played = measured && (i + 0.5) / bars.Length <= progress;
            context.DrawRectangle(played ? Palette.Primary : Palette.Waveform, null, rect, 1.5, 1.5);
        }
        if (progress > 0)
        {
            double x = Math.Clamp(progress * Bounds.Width, 4, Math.Max(4, Bounds.Width - 4));
            context.DrawEllipse(Palette.Primary, null, new Point(x, Bounds.Height / 2), 3.5, 3.5);
        }
    }
}

internal enum VoiceRecordingAction { Pause, Resume, Send, Stop, Discard }

internal sealed class VoiceNoteRecordingView : UserControl, IDisposable
{
    private readonly VoiceNoteCaptureBuffer buffer;
    private readonly VoiceWaveform waveform = new() { Height = 40 };
    private readonly TextBlock elapsed = new() { MinWidth = 42, Foreground = Palette.Primary, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock hint = new()
    {
        Text = "Slide to cancel", FontSize = 11.5, Foreground = Palette.Secondary,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
        TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false, IsVisible = false
    };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Button pause = VoiceNoteControls.ActionButton(Icons.Pause, "Pause recording");
    private readonly Button preview = VoiceNoteControls.ActionButton(Icons.Play, "Play recording");
    private readonly StackPanel actions;
    private readonly Border? holdMic;
    private readonly Border? lockGuide;
    private readonly Control[] lockArrows = [];
    private readonly Stopwatch? lockCue;
    private readonly bool offerPreview;
    private readonly Border indicator = new()
    {
        Width = 7, Height = 7, CornerRadius = new CornerRadius(4),
        Background = Palette.Recording, VerticalAlignment = VerticalAlignment.Center
    };
    private TaskCompletionSource<VoiceRecordingAction> action = NewAction();
    private bool paused;
    private double lockProgress;

    public Task<VoiceRecordingAction> NextAction => action.Task;
    public Border? HoldMic => holdMic;
    public Border? LockGuide => lockGuide;
    private static TaskCompletionSource<VoiceRecordingAction> NewAction() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public VoiceNoteRecordingView(VoiceNoteCaptureBuffer buffer, bool touchGesture, bool reduceMotion = false)
    {
        this.buffer = buffer;
        offerPreview = touchGesture || OperatingSystem.IsAndroid();
        var send = VoiceNoteControls.ActionButton(Icons.Send, "Send voice note", primary: true);
        send.Click += (_, _) => action.TrySetResult(VoiceRecordingAction.Send);
        var cancel = VoiceNoteControls.ActionButton(Icons.Trash, "Discard recording", destructive: true);
        cancel.Click += (_, _) => action.TrySetResult(VoiceRecordingAction.Discard);
        pause.Click += (_, _) => action.TrySetResult(paused ? VoiceRecordingAction.Resume : VoiceRecordingAction.Pause);
        AutomationProperties.SetName(indicator, "Recording");
        var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { indicator, elapsed } };
        preview.IsVisible = false;
        actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { preview, pause, send } };
        var trailing = new Grid { Children = { actions } };
        var track = new StackPanel { Spacing = 1, Children = { waveform, hint } };
        var row = VoiceNoteControls.Row(cancel, track, status, trailing);
        if (touchGesture)
        {
            actions.IsVisible = false;
            hint.IsVisible = true;
            holdMic = new Border
            {
                Width = 46, Height = 46, CornerRadius = new CornerRadius(23),
                Background = Palette.Recording, IsHitTestVisible = false,
                Child = Icons.Stroke(Icons.Mic, 22, Palette.Canvas)
            };
            trailing.Children.Add(holdMic);
            var guide = new StackPanel { Spacing = 1, HorizontalAlignment = HorizontalAlignment.Center };
            guide.Children.Add(Icons.Stroke(Icons.Lock, 17, Palette.Primary));
            lockArrows = new Control[3];
            for (int i = 0; i < lockArrows.Length; i++)
            {
                var arrow = Icons.Stroke(Icons.ChevronUp, 14, Palette.Primary);
                lockArrows[i] = arrow;
                guide.Children.Add(arrow);
            }
            if (!reduceMotion) lockCue = Stopwatch.StartNew();
            lockGuide = new Border
            {
                IsVisible = false, Width = 34, Padding = new Thickness(4, 8), CornerRadius = new CornerRadius(17),
                Background = Palette.Overlay, IsHitTestVisible = false,
                RenderTransform = new TranslateTransform(),
                Child = guide
            };
            AutomationProperties.SetHelpText(this, "Slide left to discard or up to lock recording.");
            SetDragProgress(0, 0);
            if (!reduceMotion)
                guide.AttachedToVisualTree += (_, _) => _ = ViewMotion.EnterAsync(guide, MotionPrefs.Hover(false), y: 8);
        }
        Content = row;
        void Update()
        {
            waveform.SetPeaks(buffer.StreamingWaveform(40));
            if (lockCue?.IsRunning == true) UpdateLockArrows();
            string duration = VoiceNoteReviewView.FormatDuration(buffer.Duration);
            if (elapsed.Text != duration) elapsed.Text = duration;
        }
        Update();
        timer.Tick += (_, _) => Update();
        timer.Start();
    }

    public void SetDragProgress(double cancel, double up)
    {
        if (lockGuide?.RenderTransform is not TranslateTransform shift) return;
        lockGuide.IsVisible = up > 0.01;
        shift.Y = -up * 8;
        lockProgress = up;
        UpdateLockArrows();
        hint.Opacity = 1 - cancel * 0.55;
    }

    private void UpdateLockArrows()
    {
        double cycle = (lockCue?.Elapsed.TotalMilliseconds ?? 0) % 900;
        for (int i = 0; i < lockArrows.Length; i++)
        {
            int step = lockArrows.Length - 1 - i;
            double progress = Math.Clamp(lockProgress * lockArrows.Length - step, 0, 1);
            double pulse = lockCue is null ? 0 : 0.6 * Math.Max(0, 1 - Math.Abs(cycle - 180 - step * 150) / 170);
            lockArrows[i].Opacity = 0.42 + 0.58 * Math.Max(progress, pulse);
        }
    }

    public void ShowHandsFree()
    {
        lockCue?.Stop();
        hint.IsVisible = false;
        actions.IsVisible = true;
        if (holdMic is not null) holdMic.IsVisible = false;
        if (lockGuide is not null) lockGuide.IsVisible = false;
        AutomationProperties.SetHelpText(this, "");
    }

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
        preview.IsVisible = offerPreview && value && buffer.Duration > TimeSpan.Zero;
        indicator.Background = value ? Palette.Secondary : Palette.Recording;
        AutomationProperties.SetName(indicator, value ? "Recording paused" : "Recording");
        waveform.SetPeaks(buffer.StreamingWaveform(40));
        elapsed.Text = VoiceNoteReviewView.FormatDuration(buffer.Duration);
        if (value) timer.Stop();
        else timer.Start();
    }

    public async Task<VoiceRecordingAction> WaitWhilePausedAsync(IVoiceNoteAudio audio, CancellationToken ct)
    {
        CancellationTokenSource? playbackStop = null;
        Task playback = Task.CompletedTask;
        async Task PlayAsync()
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            playbackStop = stop;
            VoiceNoteControls.SetAction(preview, Icons.Stop, "Stop playback");
            try
            {
                using var clip = buffer.Snapshot();
                await audio.PlayAsync(clip, stop.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                elapsed.Text = "Can’t play";
            }
            finally
            {
                playbackStop = null;
                VoiceNoteControls.SetAction(preview, Icons.Play, "Play recording");
            }
        }
        void OnPlay(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            if (playbackStop is not null) playbackStop.Cancel();
            else playback = PlayAsync();
        }
        preview.Click += OnPlay;
        try { return await NextAction.WaitAsync(ct); }
        finally
        {
            preview.Click -= OnPlay;
            playbackStop?.Cancel();
            await playback;
        }
    }

    public void Dispose() { timer.Stop(); waveform.Dispose(); }
}

internal sealed class VoiceNoteReviewView : UserControl, IDisposable
{
    private readonly VoiceWaveform waveform = new() { Height = 28 };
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
            Width = 46, Height = 46, MinWidth = 46, MinHeight = 46, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(23), HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        button.Classes.Add(primary ? "primary" : "icon-btn");
        SetAction(button, icon, name, primary, destructive);
        return button;
    }

    public static void SetAction(Button button, string icon, string name, bool primary = false, bool destructive = false)
    {
        IBrush color = primary ? Palette.Canvas : destructive ? Palette.ErrorText : Palette.Primary;
        button.Content = Icons.Stroke(icon, 20, color);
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
