using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Yinwyr.Core;

namespace Yinwyr.Views;

internal sealed partial class ChatPane
{
    private VoiceRecordingGesture? pendingVoiceHold;
    private CancellationTokenSource? voiceHintMotion;
    private VoiceNoteRecordingView? voiceRecording;
    private readonly Canvas voiceOverlay = new() { IsHitTestVisible = false, ClipToBounds = true };
    private readonly Border voiceHoldHint = new()
    {
        IsVisible = false,
        IsHitTestVisible = false,
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Top,
        Background = Palette.Overlay,
        CornerRadius = new CornerRadius(14),
        Padding = new Thickness(12, 6),
        Child = new TextBlock { Text = "Hold to record", FontSize = 13, Foreground = Palette.Primary }
    };

    private void SetVoiceRecordingOverlay(VoiceNoteRecordingView? recording)
    {
        if (voiceRecording?.LockGuide is { } oldGuide) voiceOverlay.Children.Remove(oldGuide);
        voiceRecording = recording;
        if (recording?.LockGuide is { } guide) voiceOverlay.Children.Add(guide);
    }

    private void PositionVoiceOverlay(object? sender, EventArgs e)
    {
        if (voiceHoldHint.IsVisible) Position(voiceHoldHint, voiceButton, alignRight: true);
        if (voiceRecording is { LockGuide: { IsVisible: true } guide, HoldMic: { } mic })
            Position(guide, mic, alignRight: false);

        void Position(Control overlay, Control anchor, bool alignRight)
        {
            if (anchor.TranslatePoint(default, voiceOverlay) is not { } point) return;
            double right = voiceOverlay.Bounds.Width - point.X - anchor.Bounds.Width;
            if (!alignRight) right += (anchor.Bounds.Width - overlay.Width) / 2;
            double bottom = voiceOverlay.Bounds.Height - point.Y + 8;
            if (Canvas.GetRight(overlay) != right) Canvas.SetRight(overlay, right);
            if (Canvas.GetBottom(overlay) != bottom) Canvas.SetBottom(overlay, bottom);
        }
    }

    private async void OnVoiceTouchPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Touch || pendingVoiceHold is not null ||
            !CanUseAttachments() || !AccountAvailability.CanUseVoiceNotes ||
            current is not { StagedFiles.Count: 0 } chat || VoiceNoteRequested is not { } startRecording ||
            TopLevel.GetTopLevel(this) is not { } top) return;

        e.Handled = true;
        voiceHintMotion?.Cancel();
        voiceHoldHint.IsVisible = false;
        var gesture = new VoiceRecordingGesture(top, e);
        pendingVoiceHold = gesture;
        double opacity = voiceButton.Opacity;
        voiceButton.Opacity = opacity * 0.82;
        bool transferred = false;
        try
        {
            bool held = await gesture.WaitForHoldAsync();
            if (current?.Id != chat.Id || current.StagedFiles.Count != 0 ||
                !CanUseAttachments() || !voiceButton.IsEffectivelyVisible ||
                TopLevel.GetTopLevel(this) != top) return;

            if (held)
            {
                startRecording(chat, gesture);
                transferred = true;
            }
            else if (gesture.Result.IsCompletedSuccessfully && await gesture.Result == VoiceGestureResult.Stop)
                _ = ShowVoiceHoldHintAsync();
        }
        finally
        {
            voiceButton.Opacity = opacity;
            pendingVoiceHold = null;
            if (!transferred) gesture.Dispose();
        }
    }

    private async Task ShowVoiceHoldHintAsync()
    {
        using var motion = new CancellationTokenSource();
        voiceHintMotion = motion;
        voiceHoldHint.IsVisible = true;
        PositionVoiceOverlay(this, EventArgs.Empty);
        try
        {
            if (!reducedMotion)
                await ViewMotion.EnterAsync(voiceHoldHint, MotionPrefs.Hover(false), y: 5, cancellation: motion.Token);
            await Task.Delay(TimeSpan.FromMilliseconds(1100), motion.Token);
        }
        catch (OperationCanceledException) when (motion.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(voiceHintMotion, motion))
            {
                voiceHintMotion = null;
                voiceHoldHint.IsVisible = false;
            }
        }
    }
}
