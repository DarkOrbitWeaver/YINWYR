using System.Diagnostics;
using System.Security.Cryptography;
using Avalonia.Threading;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private bool voiceSessionActive;
    private bool voiceDraftSaveFailed;
    private VoiceNoteRecordingView? activeVoiceRecording;
    private VoiceNoteReviewView? activeVoiceReview;
    private CancellationTokenSource? voiceMessagePlaybackCancellation;
    private string? voiceMessagePlaybackEventId;
    private int voiceMessagePlaybackVersion;

    private enum VoiceCaptureOutcome { Discard, KeepDraft, Send }

    public void PauseVoiceOnInterruption() => activeVoiceRecording?.RequestPause();

    internal void StopVoiceMessagePlayback()
    {
        voiceMessagePlaybackVersion++;
        var cancellation = voiceMessagePlaybackCancellation;
        voiceMessagePlaybackCancellation = null;
        voiceMessagePlaybackEventId = null;
        cancellation?.Cancel();
        shell?.UpdateVoicePlayback(null, TimeSpan.Zero, TimeSpan.Zero, false);
    }

    private void RequestVoiceMessagePlayback(string chatId, string eventId)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments || !AccountAvailability.CanUseVoiceNotes || voiceAudio is null)
            return;
        if (voiceMessagePlaybackEventId == eventId && voiceMessagePlaybackCancellation is not null)
        {
            StopVoiceMessagePlayback();
            return;
        }
        StopVoiceMessagePlayback();
        var cancellation = new CancellationTokenSource();
        voiceMessagePlaybackCancellation = cancellation;
        voiceMessagePlaybackEventId = eventId;
        int version = ++voiceMessagePlaybackVersion;
        _ = PlayVoiceMessageAsync(chatId, eventId, version, cancellation);
    }

    private async Task PlayVoiceMessageAsync(string chatId, string eventId, int version, CancellationTokenSource cancellation)
    {
        var ct = cancellation.Token;
        try
        {
            if (lifecycle is null || voiceAudio is null) return;
            byte[] bytes = await lifecycle.OpenDirectAttachmentAsync(chatId, eventId, ct).ConfigureAwait(false);
            VoiceNotePcm note;
            try { note = VoiceNotePcm.DecodeWave(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            using (note)
            {
                ct.ThrowIfCancellationRequested();
                byte[] peaks = note.Waveform(32);
                TimeSpan duration = note.Duration;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (version != voiceMessagePlaybackVersion) return;
                    shell?.UpdateVoiceMetadata(eventId, peaks, duration);
                    shell?.UpdateVoicePlayback(eventId, TimeSpan.Zero, duration, true);
                });
                var clock = Stopwatch.StartNew();
                Task? playback = null;
                try
                {
                    playback = voiceAudio.PlayAsync(note, ct);
                    while (!playback.IsCompleted)
                    {
                        await Task.WhenAny(playback, Task.Delay(100, ct)).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                        TimeSpan position = clock.Elapsed < duration ? clock.Elapsed : duration;
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            if (version == voiceMessagePlaybackVersion)
                                shell?.UpdateVoicePlayback(eventId, position, duration, true);
                        });
                    }
                    await playback.ConfigureAwait(false);
                }
                finally
                {
                    // Keep the PCM note and stop token alive until the native player has released them.
                    if (playback is not null)
                    {
                        try { await playback.ConfigureAwait(false); }
                        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException) { }
                    }
                }
            }
            if (version == voiceMessagePlaybackVersion)
            {
                voiceMessagePlaybackEventId = null;
                await Dispatcher.UIThread.InvokeAsync(() => shell?.UpdateVoicePlayback(null, TimeSpan.Zero, TimeSpan.Zero, false));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or HttpRequestException or
            CryptographicException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (version == voiceMessagePlaybackVersion)
            {
                voiceMessagePlaybackEventId = null;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    shell?.UpdateVoicePlayback(null, TimeSpan.Zero, TimeSpan.Zero, false);
                    shell?.ShowOperationError("Couldn’t play this voice note.");
                });
            }
        }
        finally
        {
            if (ReferenceEquals(voiceMessagePlaybackCancellation, cancellation))
                voiceMessagePlaybackCancellation = null;
            cancellation.Dispose();
        }
    }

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
        StopVoiceMessagePlayback();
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
                using var recording = new VoiceNoteRecordingView(buffer, gesture is not null, shell!.MotionReduced);
                activeVoiceRecording = recording;
                if (!shell.ShowVoiceComposer(chatId, recording)) return;
                if (gesture is not null) gesture.DragChanged += recording.SetDragProgress;
                VoiceCaptureOutcome outcome;
                try
                {
                    outcome = await CaptureVoiceAsync(buffer, recording, gesture, ct);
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
                finally
                {
                    if (gesture is not null) gesture.DragChanged -= recording.SetDragProgress;
                    activeVoiceRecording = null;
                }

                if (outcome == VoiceCaptureOutcome.Discard || buffer.Duration == TimeSpan.Zero) return;
                using var note = buffer.Finish();
                var draft = await SaveVoiceDraftAsync(chatId, note, ct);
                ct.ThrowIfCancellationRequested();
                if (outcome == VoiceCaptureOutcome.KeepDraft || shell.HasPendingVoiceNavigation)
                {
                    await shell.RefreshLocalWorkspaceAsync();
                    if (shell.HasPendingVoiceNavigation) shell.CompleteVoiceNavigation();
                    return;
                }
                if (vault is null || lifecycle is null) return;
                var conversation = vault.LoadConversation(chatId)
                    ?? throw new InvalidOperationException("Conversation is unavailable.");
                // Voice notes send straight through. Do not surface the internal draft as
                // a generic attachment tile with a cancel-upload button above the composer.
                shell.ClearVoiceComposer();
                if (conversation.Kind == ConversationKind.SavedMessages)
                {
                    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    await Task.Run(() => vault.AppendSavedAttachment(chatId, draft.Id, null, now, ct), ct);
                    ct.ThrowIfCancellationRequested();
                    await shell.RefreshLocalWorkspaceAsync();
                    return;
                }
                byte[] peer = conversation.PeerAccountId.ToArray();
                try
                {
                    SendOutcome result = await lifecycle.SendDirectAttachmentAsync(peer, chatId, draft.Id, null,
                        progress: null, ct);
                    ct.ThrowIfCancellationRequested();
                    await shell.RefreshLocalWorkspaceAsync();
                    if (result.EventId.Length == 0 || result.State is MessageDeliveryState.Failed or MessageDeliveryState.Uncertain)
                        shell.ShowOperationError(result.ErrorMessage ?? "Couldn’t confirm the voice note. It remains an unsent draft.");
                }
                finally { CryptographicOperations.ZeroMemory(peer); }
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

    private async Task<VoiceCaptureOutcome> CaptureVoiceAsync(VoiceNoteCaptureBuffer buffer, VoiceNoteRecordingView recording,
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
                        if (completed == capture) { await capture; return VoiceCaptureOutcome.KeepDraft; }
                        if (gesture is not null && completed == gesture.Result)
                        {
                            var touch = await gesture.Result;
                            gesture.Dispose();
                            gesture = null;
                            if (touch == VoiceGestureResult.Lock) { recording.ShowHandsFree(); continue; }
                            if (touch == VoiceGestureResult.Interrupted) return VoiceCaptureOutcome.KeepDraft;
                            return touch == VoiceGestureResult.Stop ? VoiceCaptureOutcome.Send : VoiceCaptureOutcome.Discard;
                        }
                        var action = await recording.NextAction;
                        if (action == VoiceRecordingAction.Pause) break;
                        if (action == VoiceRecordingAction.Send) return VoiceCaptureOutcome.Send;
                        if (action == VoiceRecordingAction.Stop) return VoiceCaptureOutcome.KeepDraft;
                        if (action == VoiceRecordingAction.Discard) return VoiceCaptureOutcome.Discard;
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
            var next = await recording.WaitWhilePausedAsync(voiceAudio!, ct);
            if (next == VoiceRecordingAction.Send) return VoiceCaptureOutcome.Send;
            if (next == VoiceRecordingAction.Stop) return VoiceCaptureOutcome.KeepDraft;
            if (next == VoiceRecordingAction.Discard) return VoiceCaptureOutcome.Discard;
            recording.SetPaused(false);
        }
    }

    private async Task ReviewVoiceNoteAsync(byte[] wave, CancellationToken ct)
    {
        if (voiceAudio is null || !AccountAvailability.CanUseVoiceNotes)
            throw new InvalidOperationException("Voice playback is unavailable.");
        using var note = VoiceNotePcm.DecodeWave(wave);
        using var review = new VoiceNoteReviewView(note, draft: false);
        activeVoiceReview = review;
        voiceSessionActive = true;
        Content = review;
        try { await review.RunAsync(voiceAudio, note, ct); }
        finally
        {
            activeVoiceReview = null;
            voiceSessionActive = false;
            ShowShellContent();
        }
    }
}
