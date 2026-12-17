using Yinwyr.Core;
using Yinwyr.Core.Messaging;
using System.Security.Cryptography;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private bool voiceSessionActive;

    public void CancelVoiceOnInterruption()
    {
        if (voiceSessionActive) operationCancellation?.Cancel();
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
                // A permission dialog can interrupt the touch. Require a new gesture in that case.
                if (gesture?.Result.IsCompleted == true && await gesture.Result != VoiceGestureResult.Lock) return;
                using var buffer = new VoiceNoteCaptureBuffer();
                using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct))
                using (var recording = new VoiceNoteRecordingView(buffer, gesture is not null))
                {
                    if (!shell!.ShowVoiceComposer(chatId, recording)) return;
                    Task capture = voiceAudio.CaptureAsync(buffer, stop.Token);
                    bool keep;
                    try
                    {
                        Task completed = gesture is null
                            ? await Task.WhenAny(capture, recording.Result)
                            : await Task.WhenAny(capture, recording.Result, gesture.Result);
                        if (gesture is not null && completed == gesture.Result)
                        {
                            VoiceGestureResult action = await gesture.Result;
                            gesture.Dispose();
                            if (action == VoiceGestureResult.Lock)
                            {
                                recording.ShowHandsFree();
                                completed = await Task.WhenAny(capture, recording.Result);
                                keep = completed == capture || await recording.Result;
                            }
                            else keep = action == VoiceGestureResult.Stop;
                        }
                        else keep = completed == capture || await recording.Result;
                    }
                    finally
                    {
                        stop.Cancel();
                        try { await capture; }
                        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                    }
                    ct.ThrowIfCancellationRequested();
                    if (!keep || buffer.Duration == TimeSpan.Zero) return;
                }
                using var note = buffer.Finish();
                using var review = new VoiceNoteReviewView(note, draft: true);
                if (!shell!.ShowVoiceComposer(chatId, review)) return;
                if (!await review.RunAsync(voiceAudio, note, ct)) return;
                ct.ThrowIfCancellationRequested();
                // The vault rejects an existing attachment draft in the same transaction.
                await lifecycle!.StageDirectVoiceNoteAsync(chatId, note, ct);
                await shell!.RefreshLocalWorkspaceAsync();
            }
            finally
            {
                shell?.ClearVoiceComposer();
            }
        });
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
