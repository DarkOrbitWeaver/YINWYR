using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Threading;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Platform;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private readonly IMediaPlaybackHost? mediaPlaybackHost;
    private IMediaPlayback? mediaPlayback;
    private Action? mediaPlaybackStateHandler;
    private CancellationTokenSource? mediaPlaybackPolling;
    private Task? mediaPlaybackPollTask;

    private void WireMediaEvents(AppShellView workspace)
    {
        workspace.MediaTogglePlaybackRequested += RequestMediaToggle;
        workspace.MediaCloseRequested += RequestMediaClose;
        workspace.MediaSeekRequested += RequestMediaSeek;
    }

    private void UnwireMediaEvents(AppShellView workspace)
    {
        workspace.MediaTogglePlaybackRequested -= RequestMediaToggle;
        workspace.MediaCloseRequested -= RequestMediaClose;
        workspace.MediaSeekRequested -= RequestMediaSeek;
    }

    private async Task StartAudioPlaybackAsync(AttachmentInfo info, byte[] bytes, CancellationToken ct)
    {
        if (mediaPlaybackHost is null) throw new InvalidOperationException("Audio playback is unavailable.");
        await StopMediaPlaybackAsync().ConfigureAwait(false);
        IMediaPlayback playback = await mediaPlaybackHost.OpenAudioAsync(bytes, info.Name, ct).ConfigureAwait(false);
        mediaPlayback = playback;
        mediaPlaybackStateHandler = () => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(mediaPlayback, playback)) UpdateMediaPlaybackUi(playback);
        });
        playback.StateChanged += mediaPlaybackStateHandler;
        string title = Path.GetFileNameWithoutExtension(info.Name) is { Length: > 0 } stem ? stem : info.Name;
        await Dispatcher.UIThread.InvokeAsync(() => shell?.ShowMediaBar(title, playback.Duration));
        await playback.PlayAsync().ConfigureAwait(false);
        var polling = new CancellationTokenSource();
        mediaPlaybackPolling = polling;
        mediaPlaybackPollTask = PollMediaPlaybackAsync(playback, polling.Token);
        await Dispatcher.UIThread.InvokeAsync(() => UpdateMediaPlaybackUi(playback));
    }

    private async Task PollMediaPlaybackAsync(IMediaPlayback playback, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && ReferenceEquals(mediaPlayback, playback))
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (ReferenceEquals(mediaPlayback, playback)) UpdateMediaPlaybackUi(playback);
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
        if (mediaPlayback is not { } playback) return;
        _ = ToggleMediaPlaybackAsync(playback);
    }

    private async Task ToggleMediaPlaybackAsync(IMediaPlayback playback)
    {
        try
        {
            if (playback.IsPlaying) playback.Pause();
            else await playback.PlayAsync().ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() => UpdateMediaPlaybackUi(playback));
        }
        catch (Exception ex) when (IsMediaPlaybackFailure(ex))
        {
            Trace.TraceWarning($"Audio playback toggle failed ({ex.GetType().Name}).");
            await Dispatcher.UIThread.InvokeAsync(() => shell?.ShowOperationError("Couldn't play this audio."));
        }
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

    private async Task StopMediaPlaybackAsync()
    {
        IMediaPlayback? playback = Interlocked.Exchange(ref mediaPlayback, null);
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
        if (playback is not null)
        {
            Action? handler = mediaPlaybackStateHandler;
            mediaPlaybackStateHandler = null;
            if (handler is not null) playback.StateChanged -= handler;
            try { await playback.StopAsync().ConfigureAwait(false); }
            catch (Exception ex) when (IsMediaPlaybackFailure(ex))
            {
                Trace.TraceWarning($"Audio stop failed ({ex.GetType().Name}).");
            }
            await playback.DisposeAsync().ConfigureAwait(false);
        }
        if (Dispatcher.UIThread.CheckAccess()) shell?.HideMediaBar();
        else await Dispatcher.UIThread.InvokeAsync(() => shell?.HideMediaBar());
    }

    private static bool IsMediaPlaybackFailure(Exception ex) =>
        ex is IOException or InvalidDataException or InvalidOperationException or NotSupportedException or COMException;
}
