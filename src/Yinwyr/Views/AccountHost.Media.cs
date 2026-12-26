using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Yinwyr.Core.Media;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Platform;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private readonly IMediaPlaybackHost? mediaPlaybackHost;
    private readonly SemaphoreSlim mediaGate = new(1, 1);
    private IMediaPlayback? mediaPlayback;
    private Action? mediaPlaybackStateHandler;
    private Action? mediaPlaybackEndedHandler;
    private CancellationTokenSource? mediaPlaybackPolling;
    private Task? mediaPlaybackPollTask;
    private CancellationTokenSource? mediaActiveLoad;
    private IReadOnlyList<AudioPlaybackItem> mediaQueue = [];
    private string? mediaChatId;
    private int mediaIndex = -1;
    private int mediaRequestedIndex = -1;
    private int mediaSessionVersion;
    private MediaRepeatMode mediaRepeat = MediaRepeatMode.Off;
    private double musicRate = 1, voiceRate = 1;
    private bool PlayingVoice => mediaIndex >= 0 && mediaIndex < mediaQueue.Count && mediaQueue[mediaIndex].IsVoice;
    private double MediaRate
    {
        get => PlayingVoice ? voiceRate : musicRate;
        set
        {
            if (PlayingVoice) voiceRate = value;
            else musicRate = value;
        }
    }
    private double mediaVolume = 1;

    private void WireMediaEvents(AppShellView workspace)
    {
        workspace.AudioQueueRequested += RequestAudioQueue;
        workspace.MediaTogglePlaybackRequested += RequestMediaToggle;
        workspace.MediaPreviousRequested += RequestMediaPrevious;
        workspace.MediaNextRequested += RequestMediaNext;
        workspace.MediaPlaybackRateRequested += RequestMediaPlaybackRate;
        workspace.MediaRepeatRequested += RequestMediaRepeat;
        workspace.MediaCloseRequested += RequestMediaClose;
        workspace.MediaRetryRequested += RequestMediaRetry;
        workspace.MediaQueueIndexRequested += RequestMediaQueueIndex;
        workspace.MediaSeekRequested += RequestMediaSeek;
        workspace.MediaVolumeRequested += RequestMediaVolume;
    }

    private void UnwireMediaEvents(AppShellView workspace)
    {
        workspace.AudioQueueRequested -= RequestAudioQueue;
        workspace.MediaTogglePlaybackRequested -= RequestMediaToggle;
        workspace.MediaPreviousRequested -= RequestMediaPrevious;
        workspace.MediaNextRequested -= RequestMediaNext;
        workspace.MediaPlaybackRateRequested -= RequestMediaPlaybackRate;
        workspace.MediaRepeatRequested -= RequestMediaRepeat;
        workspace.MediaCloseRequested -= RequestMediaClose;
        workspace.MediaRetryRequested -= RequestMediaRetry;
        workspace.MediaQueueIndexRequested -= RequestMediaQueueIndex;
        workspace.MediaSeekRequested -= RequestMediaSeek;
        workspace.MediaVolumeRequested -= RequestMediaVolume;
    }

    private void RequestAudioQueue(string chatId, IReadOnlyList<AudioPlaybackItem> items, int index)
    {
        if (mediaPlaybackHost is null || !CanUseWorkspace() || pinLocked || platformContentHidden || items.Count == 0) return;
        _ = StartAudioQueueAsync(chatId, items.ToArray(), Math.Clamp(index, 0, items.Count - 1));
    }

    private void ShowMediaSelection(string chatId, IReadOnlyList<AudioPlaybackItem> items, int index)
    {
        if (shell is not { } workspace || index < 0 || index >= items.Count) return;
        var item = items[index];
        string detail = (items.Count > 1 ? $"{index + 1} of {items.Count} · " : "") +
            AttachmentPresentation.Size(item.ByteCount);
        workspace.UpdateMediaQueue(items, index, chatId);
        workspace.ShowMediaLoading(item.Title, index > 0, index + 1 < items.Count,
            MediaRate, mediaRepeat, mediaVolume, detail);
    }

    private async Task StartAudioQueueAsync(string chatId, IReadOnlyList<AudioPlaybackItem> items, int startIndex)
    {
        CancelActiveMediaLoad();
        await mediaGate.WaitAsync().ConfigureAwait(false);
        int session;
        try
        {
            if (pinLocked || platformContentHidden) return;
            mediaSessionVersion++;
            session = mediaSessionVersion;
            mediaQueue = items;
            mediaChatId = chatId;
            mediaIndex = startIndex;
            mediaRequestedIndex = startIndex;
            await StopCurrentPlaybackCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            mediaGate.Release();
        }
        await PlayMediaIndexAsync(session, startIndex).ConfigureAwait(false);
    }

    private async Task PlayMediaIndexAsync(int session, int index)
    {
        var load = new CancellationTokenSource();
        WriteableBitmap? pendingArtwork = null;
        bool downloading = false;
        var previous = Interlocked.Exchange(ref mediaActiveLoad, load);
        previous?.Cancel();
        try
        {
            void ShowSelection()
            {
                if (pinLocked || platformContentHidden || load.IsCancellationRequested ||
                    session != mediaSessionVersion || index != mediaRequestedIndex ||
                    mediaChatId is not { } chatId) return;
                ShowMediaSelection(chatId, mediaQueue, index);
            }
            if (Dispatcher.UIThread.CheckAccess()) ShowSelection();
            else await Dispatcher.UIThread.InvokeAsync(ShowSelection);

            await mediaGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (pinLocked || platformContentHidden || load.IsCancellationRequested ||
                    session != mediaSessionVersion || index != mediaRequestedIndex ||
                    mediaChatId is not { } chatId || index < 0 || index >= mediaQueue.Count || mediaPlaybackHost is null)
                    return;
                await StopCurrentPlaybackCoreAsync().ConfigureAwait(false);
                var item = mediaQueue[index];
                bool hasPrevious = index > 0;
                bool hasNext = index + 1 < mediaQueue.Count;
                string detail = (mediaQueue.Count > 1 ? $"{index + 1} of {mediaQueue.Count} · " : "") +
                    AttachmentPresentation.Size(item.ByteCount);
                var progress = new MediaDownloadProgress(value => Dispatcher.UIThread.Post(() =>
                {
                    if (!load.IsCancellationRequested && session == mediaSessionVersion && index == mediaRequestedIndex)
                        shell?.UpdateMediaLoadingProgress(value.CompletedBytes, value.TotalBytes);
                }));
                var owner = lifecycle ?? throw new InvalidOperationException("The workspace is closed.");
                byte[] bytes;
                if (ChatPane.TryDraftAudioEventId(item.EventId, out Guid draftAudioId))
                {
                    // Local attachment review plays directly from the encrypted draft without
                    // sending or duplicating it into the conversation cache.
                    bytes = await Task.Run(() => owner.OpenDirectAudioDraftAsync(chatId, draftAudioId, load.Token), load.Token)
                        .ConfigureAwait(false);
                }
                else
                {
                    byte[]? cached = null;
                    if (vault is { } activeVault && chatId.Length == 64)
                    {
                        byte[]? group = null;
                        try { group = Convert.FromHexString(chatId); }
                        catch (FormatException) { }
                        if (group is not null)
                        {
                            var cachedGroup = group;
                            cached = await Task.Run(() => item.IsVoice
                                ? activeVault.OpenCachedVoiceAttachment(chatId, item.EventId, cachedGroup, load.Token)
                                : activeVault.OpenCachedAudioAttachment(chatId, item.EventId, cachedGroup, load.Token), load.Token)
                                .ConfigureAwait(false);
                        }
                    }
                    // Cached media is local; only an uncached item waits on the network-operation gate.
                    downloading = cached is null;
                    bytes = cached ?? await Task.Run(
                        () => owner.OpenDirectAttachmentAsync(chatId, item.EventId, load.Token, progress), load.Token)
                        .ConfigureAwait(false);
                    downloading = false;
                }
                byte[]? voicePeaks = null;
                TimeSpan voiceDuration = default;
                if (item.IsVoice)
                {
                    try
                    {
                        using var note = VoiceNotePcm.DecodeWave(bytes);
                        voicePeaks = note.Waveform(32);
                        voiceDuration = note.Duration;
                    }
                    catch (InvalidDataException) { }
                }
                IMediaPlayback playback;
                try
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!load.IsCancellationRequested && session == mediaSessionVersion && index == mediaRequestedIndex)
                            shell?.MarkMediaOpening();
                    });
                    pendingArtwork = await Task.Run(() => TryDecodeEmbeddedArtwork(bytes, load.Token), load.Token).ConfigureAwait(false);
                    playback = await Task.Run(() => mediaPlaybackHost.OpenAudioAsync(bytes, item.Name, load.Token), load.Token)
                        .ConfigureAwait(false);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(bytes);
                }
                if (load.IsCancellationRequested || session != mediaSessionVersion || index != mediaRequestedIndex)
                {
                    if (pendingArtwork is not null)
                    {
                        AttachmentBitmap.ClearAndDispose(pendingArtwork);
                        pendingArtwork = null;
                    }
                    await playback.DisposeAsync().ConfigureAwait(false);
                    return;
                }

                mediaPlayback = playback;
                mediaIndex = index;
                mediaPlaybackStateHandler = () => Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(mediaPlayback, playback)) UpdateMediaPlaybackUi(playback);
                });
                mediaPlaybackEndedHandler = () => Dispatcher.UIThread.Post(() =>
                {
                    _ = HandleMediaPlaybackEndedAsync(playback);
                });
                playback.StateChanged += mediaPlaybackStateHandler;
                playback.PlaybackEnded += mediaPlaybackEndedHandler;

                try { playback.Volume = mediaVolume; }
                catch (Exception ex) when (IsMediaPlaybackFailure(ex)) { mediaVolume = 1; }
                await playback.PlayAsync().ConfigureAwait(false);
                if (MediaRate != 1)
                {
                    try
                    {
                        playback.PlaybackRate = MediaRate;
                        if (!playback.IsPlaying) playback.Pause();
                    }
                    catch (Exception ex) when (IsMediaPlaybackFailure(ex) || ex is ArgumentException)
                    {
                        Trace.TraceWarning($"Audio rate failed ({ex.GetType().Name}).");
                        MediaRate = 1;
                    }
                }
                if (session != mediaSessionVersion || index != mediaRequestedIndex)
                {
                    if (pendingArtwork is not null)
                    {
                        AttachmentBitmap.ClearAndDispose(pendingArtwork);
                        pendingArtwork = null;
                    }
                    await StopCurrentPlaybackCoreAsync().ConfigureAwait(false);
                    return;
                }

                bool artworkShown = false;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (session == mediaSessionVersion && ReferenceEquals(mediaPlayback, playback))
                    {
                        shell?.ShowMediaBar(item.Title, playback.Duration, hasPrevious, hasNext,
                            MediaRate, mediaRepeat, mediaVolume, detail, pendingArtwork);
                        artworkShown = shell is not null;
                    }
                });
                if (artworkShown) pendingArtwork = null;
                else if (pendingArtwork is not null)
                {
                    AttachmentBitmap.ClearAndDispose(pendingArtwork);
                    pendingArtwork = null;
                }
                if (voicePeaks is not null)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (session == mediaSessionVersion && ReferenceEquals(mediaPlayback, playback))
                            shell?.UpdateVoiceMetadata(item.EventId, voicePeaks, voiceDuration);
                    });
                }

                var polling = new CancellationTokenSource();
                mediaPlaybackPolling = polling;
                mediaPlaybackPollTask = PollMediaPlaybackAsync(playback, polling.Token);
                await Dispatcher.UIThread.InvokeAsync(() => UpdateMediaPlaybackUi(playback));
            }
            finally
            {
                mediaGate.Release();
            }
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception ex) when (IsMediaPlaybackFailure(ex) || ex is HttpRequestException or CryptographicException or
            TimeoutException or OperationCanceledException)
        {
            Trace.TraceWarning($"Audio open failed ({ex.GetType().Name}).");
            if (!load.IsCancellationRequested && session == mediaSessionVersion && index == mediaRequestedIndex)
            {
                string title = index >= 0 && index < mediaQueue.Count ? mediaQueue[index].Title : "Audio";
                string message = downloading && ex is (HttpRequestException or IOException or TimeoutException)
                    ? "Couldn't download this audio. Check your connection and try again."
                    : "This audio couldn't be opened.";
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (load.IsCancellationRequested || session != mediaSessionVersion || index != mediaRequestedIndex) return;
                    shell?.ShowOperationError(message);
                    shell?.ShowMediaError(title, message);
                });
            }
        }
        finally
        {
            if (pendingArtwork is not null) AttachmentBitmap.ClearAndDispose(pendingArtwork);
            Interlocked.CompareExchange(ref mediaActiveLoad, null, load);
            load.Dispose();
        }
    }

    private static WriteableBitmap? TryDecodeEmbeddedArtwork(byte[] audioBytes, CancellationToken ct)
    {
        byte[]? artwork = null;
        try
        {
            artwork = AudioArtwork.TryExtract(audioBytes);
            if (artwork is null) return null;
            try
            {
                using var decoded = AttachmentImageDecoder.DecodeThumbnail(artwork, ct, 512);
                return AttachmentBitmap.Create(decoded);
            }
            catch (InvalidDataException)
            {
                return null;
            }
        }
        finally
        {
            if (artwork is not null) CryptographicOperations.ZeroMemory(artwork);
        }
    }

    private async Task PollMediaPlaybackAsync(IMediaPlayback playback, CancellationToken ct)
    {
        bool playing = true;
        try
        {
            while (!ct.IsCancellationRequested && ReferenceEquals(mediaPlayback, playback))
            {
                await Task.Delay(playing ? 250 : 1000, ct).ConfigureAwait(false);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!ReferenceEquals(mediaPlayback, playback)) return;
                    playing = playback.IsPlaying;
                    shell?.UpdateMediaBar(playback.Position, playback.Duration, playing);
                });
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private void UpdateMediaPlaybackUi(IMediaPlayback playback)
    {
        if (!ReferenceEquals(mediaPlayback, playback)) return;
        shell?.UpdateMediaBar(playback.Position, playback.Duration, playback.IsPlaying);
    }

    private void RequestMediaToggle()
    {
        if (shell?.MediaLoading == true) return;
        if (mediaPlayback is not { } playback) return;
        _ = ToggleMediaPlaybackAsync(playback);
    }

    private async Task ToggleMediaPlaybackAsync(IMediaPlayback playback)
    {
        try
        {
            if (playback.IsPlaying)
            {
                playback.Pause();
            }
            else
            {
                if (playback.Duration > TimeSpan.Zero && playback.Position >= playback.Duration - TimeSpan.FromMilliseconds(250))
                    await playback.SeekAsync(TimeSpan.Zero).ConfigureAwait(false);
                await playback.PlayAsync().ConfigureAwait(false);
            }
            await Dispatcher.UIThread.InvokeAsync(() => UpdateMediaPlaybackUi(playback));
        }
        catch (Exception ex) when (IsMediaPlaybackFailure(ex))
        {
            Trace.TraceWarning($"Audio playback toggle failed ({ex.GetType().Name}).");
            await Dispatcher.UIThread.InvokeAsync(() => shell?.ShowOperationError("Couldn't play this audio."));
        }
    }

    private void RequestMediaPrevious()
    {
        int currentIndex = mediaRequestedIndex >= 0 ? mediaRequestedIndex : mediaIndex;
        if (currentIndex <= 0 || mediaQueue.Count == 0) return;
        int session = mediaSessionVersion;
        int target = currentIndex - 1;
        mediaRequestedIndex = target;
        _ = PlayMediaIndexAsync(session, target);
    }

    private void RequestMediaNext()
    {
        int currentIndex = mediaRequestedIndex >= 0 ? mediaRequestedIndex : mediaIndex;
        if (currentIndex < 0 || currentIndex + 1 >= mediaQueue.Count) return;
        int session = mediaSessionVersion;
        int target = currentIndex + 1;
        mediaRequestedIndex = target;
        _ = PlayMediaIndexAsync(session, target);
    }

    private async Task HandleMediaPlaybackEndedAsync(IMediaPlayback playback)
    {
        if (!ReferenceEquals(mediaPlayback, playback)) return;
        // A voice note must finish even if the last song was on repeat.
        if (PlayingVoice)
        {
            await Dispatcher.UIThread.InvokeAsync(() => UpdateMediaPlaybackUi(playback));
            return;
        }
        if (mediaRepeat == MediaRepeatMode.One)
        {
            try
            {
                await playback.SeekAsync(TimeSpan.Zero).ConfigureAwait(false);
                await playback.PlayAsync().ConfigureAwait(false);
                await Dispatcher.UIThread.InvokeAsync(() => UpdateMediaPlaybackUi(playback));
            }
            catch (Exception ex) when (IsMediaPlaybackFailure(ex))
            {
                Trace.TraceWarning($"Audio repeat failed ({ex.GetType().Name}).");
            }
            return;
        }
        int next = mediaIndex + 1;
        if (next >= mediaQueue.Count && mediaRepeat == MediaRepeatMode.All && mediaQueue.Count > 0)
            next = 0;
        if (next < mediaQueue.Count)
        {
            int session = mediaSessionVersion;
            mediaRequestedIndex = next;
            await PlayMediaIndexAsync(session, next).ConfigureAwait(false);
            return;
        }
        await Dispatcher.UIThread.InvokeAsync(() => UpdateMediaPlaybackUi(playback));
    }

    private void RequestMediaPlaybackRate()
    {
        double next = MediaRate switch
        {
            < 1.2 => 1.25,
            < 1.4 => 1.5,
            < 1.9 => 2,
            _ => 1
        };
        if (mediaPlayback is { } playback)
        {
            _ = ApplyMediaPlaybackRateAsync(playback, next);
            return;
        }
        MediaRate = next;
        shell?.SetMediaPlaybackRate(MediaRate);
    }

    private async Task ApplyMediaPlaybackRateAsync(IMediaPlayback playback, double rate)
    {
        try
        {
            bool wasPlaying = playback.IsPlaying;
            playback.PlaybackRate = rate;
            if (!wasPlaying) playback.Pause();
            MediaRate = rate;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ReferenceEquals(mediaPlayback, playback)) shell?.SetMediaPlaybackRate(MediaRate);
            });
        }
        catch (Exception ex) when (IsMediaPlaybackFailure(ex) || ex is ArgumentException)
        {
            Trace.TraceWarning($"Audio rate change failed ({ex.GetType().Name}).");
            await Dispatcher.UIThread.InvokeAsync(() => shell?.ShowOperationError("Playback speed isn't supported for this audio."));
        }
    }

    private void RequestMediaRepeat()
    {
        mediaRepeat = mediaRepeat switch
        {
            MediaRepeatMode.Off => MediaRepeatMode.All,
            MediaRepeatMode.All => MediaRepeatMode.One,
            _ => MediaRepeatMode.Off
        };
        shell?.SetMediaRepeat(mediaRepeat);
    }

    private void RequestMediaVolume(double volume)
    {
        mediaVolume = Math.Clamp(volume, 0, 1);
        if (mediaPlayback is { } playback)
        {
            try { playback.Volume = mediaVolume; }
            catch (Exception ex) when (IsMediaPlaybackFailure(ex))
            {
                Trace.TraceWarning($"Audio volume change failed ({ex.GetType().Name}).");
            }
        }
        shell?.SetMediaVolume(mediaVolume);
    }

    private void RequestMediaSeek(TimeSpan position)
    {
        if (mediaPlayback is not { } playback) return;
        _ = SeekMediaPlaybackAsync(playback, position);
    }

    private async Task SeekMediaPlaybackAsync(IMediaPlayback playback, TimeSpan position)
    {
        try
        {
            await playback.SeekAsync(position).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() => UpdateMediaPlaybackUi(playback));
        }
        catch (Exception ex) when (IsMediaPlaybackFailure(ex))
        {
            Trace.TraceWarning($"Audio seek failed ({ex.GetType().Name}).");
        }
    }

    private void RequestMediaClose() => _ = StopMediaPlaybackAsync();

    private void RequestMediaQueueIndex(int index)
    {
        if (index < 0 || index >= mediaQueue.Count) return;
        int session = mediaSessionVersion;
        mediaRequestedIndex = index;
        _ = PlayMediaIndexAsync(session, index);
    }

    private void RequestMediaRetry()
    {
        int target = mediaRequestedIndex >= 0 ? mediaRequestedIndex : mediaIndex;
        if (target < 0 || target >= mediaQueue.Count) return;
        mediaRequestedIndex = target;
        _ = PlayMediaIndexAsync(mediaSessionVersion, target);
    }

    private async Task StopMediaPlaybackAsync()
    {
        CancelActiveMediaLoad();
        await mediaGate.WaitAsync().ConfigureAwait(false);
        try
        {
            mediaSessionVersion++;
            mediaRequestedIndex = -1;
            mediaQueue = [];
            mediaChatId = null;
            mediaIndex = -1;
            await StopCurrentPlaybackCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            mediaGate.Release();
        }
        if (Dispatcher.UIThread.CheckAccess()) shell?.HideMediaBar();
        else await Dispatcher.UIThread.InvokeAsync(() => shell?.HideMediaBar());
    }

    private async Task StopCurrentPlaybackCoreAsync()
    {
        CancellationTokenSource? polling = Interlocked.Exchange(ref mediaPlaybackPolling, null);
        polling?.Cancel();
        Task? pollTask = mediaPlaybackPollTask;
        mediaPlaybackPollTask = null;
        if (pollTask is not null)
        {
            try { await pollTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        polling?.Dispose();

        IMediaPlayback? playback = Interlocked.Exchange(ref mediaPlayback, null);
        if (playback is null) return;
        Action? stateHandler = mediaPlaybackStateHandler;
        Action? endedHandler = mediaPlaybackEndedHandler;
        mediaPlaybackStateHandler = null;
        mediaPlaybackEndedHandler = null;
        if (stateHandler is not null) playback.StateChanged -= stateHandler;
        if (endedHandler is not null) playback.PlaybackEnded -= endedHandler;
        try { await playback.StopAsync().ConfigureAwait(false); }
        catch (Exception ex) when (IsMediaPlaybackFailure(ex))
        {
            Trace.TraceWarning($"Audio stop failed ({ex.GetType().Name}).");
        }
        try { await playback.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) when (IsMediaPlaybackFailure(ex))
        {
            Trace.TraceWarning($"Audio dispose failed ({ex.GetType().Name}).");
        }
    }

    private void CancelActiveMediaLoad()
    {
        var active = Interlocked.Exchange(ref mediaActiveLoad, null);
        active?.Cancel();
    }

    private static bool IsMediaPlaybackFailure(Exception ex) =>
        ex is IOException or InvalidDataException or InvalidOperationException or NotSupportedException or COMException;

    private sealed class MediaDownloadProgress(Action<AttachmentProgress> changed) : IProgress<AttachmentProgress>
    {
        public void Report(AttachmentProgress value) => changed(value);
    }
}
