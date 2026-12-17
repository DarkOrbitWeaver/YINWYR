using Yinwyr.Core.Messaging;

namespace Yinwyr.Core.Platform;

public interface IVoiceNoteAudio
{
    // Request access only after the user explicitly starts recording.
    Task<bool> RequestMicrophoneAccessAsync(CancellationToken ct);

    // Stop ends capture and releases the device before this task completes.
    Task CaptureAsync(VoiceNoteCaptureBuffer buffer, CancellationToken stop);

    // The caller owns the note and must keep it alive until playback stops.
    Task PlayAsync(VoiceNotePcm note, CancellationToken stop);
}
