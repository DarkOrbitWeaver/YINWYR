using System.Security.Cryptography;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private bool voiceSessionActive;
    private bool voiceDraftSaveFailed;
    private VoiceNoteRecordingView? activeVoiceRecording;
    private VoiceNoteReviewView? activeVoiceReview;

    public void PauseVoiceOnInterruption() => activeVoiceRecording?.RequestPause();

    private void StopVoiceForNavigation()
    {
        if (activeVoiceRecording is { } recording) recording.RequestStop();
        else activeVoiceReview?.KeepDraft();
    }

    private void RequestVoiceDraftReview(string chatId, Guid id)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments || !AccountAvailability.CanUseVoiceNotes || voiceAudio is null) return;
        voiceSessionActive = true;
        BeginWorkspace(async ct =>
        {
            byte[] wave = await lifecycle!.OpenDirectVoiceDraftAsync(chatId, id, ct);
            try { await ReviewVoiceNoteAsync(wave, ct); }
            finally { CryptographicOperations.ZeroMemory(wave); }
        });
    }

    private void RequestVoiceNote(string chatId, VoiceRecordingGesture? gesture)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments || !AccountAvailability.CanUseVoiceNotes || voiceAudio is null)
        {
            gesture?.Dispose();
            return;
        }
        voiceSessionActive = true;
        activeVoiceGesture = gesture;
        BeginWorkspace(async ct =>
        {
            try
            {
                if (!await voiceAudio.RequestMicrophoneAccessAsync(ct))
                {
                    shell!.ShowOperationError("Microphone access is required to record a voice note.");
                    return;
                }
                ct.ThrowIfCancellationRequested();
                // The permission dialog can end the original touch gesture.
                if (gesture?.Result.IsCompleted == true && await gesture.Result != VoiceGestureResult.Lock) return;

                using var buffer = new VoiceNoteCaptureBuffer();
                using var recording = new VoiceNoteRecordingView(buffer, gesture is not null);
                activeVoiceRecording = recording;
                if (!shell!.ShowVoiceComposer(chatId, recording)) return;
                bool keep;
                try
                {
                    keep = await CaptureVoiceAsync(buffer, recording, gesture, ct);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
                {
                    // The lock waits for this operation before closing the vault. Keep captured audio
                    // in the encrypted draft slot before releasing the buffer.
                    if (buffer.Duration > TimeSpan.Zero)
                    {
                        using var interrupted = buffer.Finish();
                        await SaveVoiceDraftAsync(chatId, interrupted, ct);
                    }
                    throw;
                }
                finally { activeVoiceRecording = null; }

                if (!keep || buffer.Duration == TimeSpan.Zero) return;
                using var note = buffer.Finish();
                var draft = await SaveVoiceDraftAsync(chatId, note, ct);
                ct.ThrowIfCancellationRequested();
                await shell.RefreshLocalWorkspaceAsync();
                if (shell.HasPendingVoiceNavigation)
                {
                    shell.CompleteVoiceNavigation();
                    return;
                }

                using var review = new VoiceNoteReviewView(note, draft: true);
                activeVoiceReview = review;
                if (!shell.ShowVoiceComposer(chatId, review)) return;
                bool keepDraft = await review.RunAsync(voiceAudio, note, ct);
                ct.ThrowIfCancellationRequested();
                if (!keepDraft)
                {
                    await lifecycle!.DiscardDirectAttachmentDraftAsync(chatId, draft.Id, ct);
                    await shell.RefreshLocalWorkspaceAsync();
                }
                if (shell.HasPendingVoiceNavigation) shell.CompleteVoiceNavigation();
            }
            finally
            {
                activeVoiceRecording = null;
                activeVoiceReview = null;
                shell?.ClearVoiceComposer();
                shell?.CancelVoiceNavigation();
            }
        });
    }

    private async Task<AttachmentDraft> SaveVoiceDraftAsync(string chatId, VoiceNotePcm note, CancellationToken ct)
    {
        try
        {
            return await lifecycle!.StageDirectVoiceNoteAsync(chatId, note, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or
            CryptographicException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (ct.IsCancellationRequested) voiceDraftSaveFailed = true;
            throw;
        }
    }

    private async Task<bool> CaptureVoiceAsync(VoiceNoteCaptureBuffer buffer, VoiceNoteRecordingView recording,
        VoiceRecordingGesture? gesture, CancellationToken ct)
    {
        while (true)
        {
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                Task capture = voiceAudio!.CaptureAsync(buffer, stop.Token);
                try
                {
                    while (true)
                    {
                        Task completed = gesture is null
                            ? await Task.WhenAny(capture, recording.NextAction)
                            : await Task.WhenAny(capture, recording.NextAction, gesture.Result);
                        if (completed == capture) { await capture; return true; }
                        if (gesture is not null && completed == gesture.Result)
                        {
                            var touch = await gesture.Result;
                            gesture.Dispose();
                            gesture = null;
                            if (touch == VoiceGestureResult.Lock) { recording.ShowHandsFree(); continue; }
                            if (touch == VoiceGestureResult.Interrupted) break;
                            return touch == VoiceGestureResult.Stop;
                        }
                        var action = await recording.NextAction;
                        if (action == VoiceRecordingAction.Pause) break;
                        if (action == VoiceRecordingAction.Stop) return true;
                        if (action == VoiceRecordingAction.Discard) return false;
                    }
                }
                finally
                {
                    // Closing the device also flushes its final partial buffer.
                    stop.Cancel();
                    try { await capture; }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                }
            }
            ct.ThrowIfCancellationRequested();
            gesture?.Dispose();
            gesture = null;
            recording.ShowHandsFree();
            recording.SetPaused(true);
            var next = await recording.NextAction.WaitAsync(ct);
            if (next == VoiceRecordingAction.Stop) return true;
            if (next == VoiceRecordingAction.Discard) return false;
            recording.SetPaused(false);
        }
    }

    private async Task ReviewVoiceNoteAsync(byte[] wave, CancellationToken ct)
    {
        if (voiceAudio is null || !AccountAvailability.CanUseVoiceNotes)
            throw new InvalidOperationException("Voice playback is unavailable.");
        using var note = VoiceNotePcm.DecodeWave(wave);
        using var review = new VoiceNoteReviewView(note, draft: false);
        voiceSessionActive = true;
        Content = review;
        try { await review.RunAsync(voiceAudio, note, ct); }
        finally
        {
            voiceSessionActive = false;
            if (!stopping && locking is null && shell is not null) Content = shell;
        }
    }
}
