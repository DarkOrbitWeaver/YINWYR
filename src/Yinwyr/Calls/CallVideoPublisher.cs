using System.Diagnostics;
using System.Security.Cryptography;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using Vpx.Net;
using Yinwyr.Core.Calls;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Platform;

namespace Yinwyr.Calls;

// Encodes one local video source with VP8, protects every frame with the
// MLS-bound SFrame key for this track kind, and sends it through the SFU.
internal sealed class CallVideoPublisher : IAsyncDisposable
{
    private readonly AccountLifecycle lifecycle;
    private readonly DirectCallSession call;
    private readonly SfuSessionInfo sfu;
    private readonly ICallVideoSource source;
    private readonly RTCConfiguration rtcConfiguration;
    private readonly Action<CallVideoFrame> preview;
    private readonly Action<string> failed;
    private readonly VP8Codec encoder = new() { BaseQIndex = 28, KeyframeIntervalFrames = 30 };
    private RTCPeerConnection? publisher;
    private CallMediaKey? outboundKey;
    private int started;
    private int stopped;
    private int disposed;

    internal CallTrackKind Kind { get; }

    internal CallVideoPublisher(AccountLifecycle lifecycle, DirectCallSession call, SfuSessionInfo sfu,
        CallTrackKind kind, ICallVideoSource source, RTCConfiguration rtcConfiguration,
        Action<CallVideoFrame> preview, Action<string> failed)
    {
        this.lifecycle = lifecycle;
        this.call = call;
        this.sfu = sfu;
        this.source = source;
        this.rtcConfiguration = rtcConfiguration;
        this.preview = preview;
        this.failed = failed;
        Kind = kind;
    }

    internal async Task StartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (Interlocked.Exchange(ref started, 1) != 0)
            throw new InvalidOperationException("Video is already started.");
        try
        {
            var peer = new RTCPeerConnection(rtcConfiguration);
            publisher = peer;
            peer.addTrack(new MediaStreamTrack(encoder.SupportedFormats, MediaStreamStatusEnum.SendRecv));
            var offer = peer.createOffer();
            await peer.setLocalDescription(offer).ConfigureAwait(false);
            string offerSdp = offer.sdp.ToString();
            string mid = CallRtc.ExtractMid(offerSdp, "video");
            SfuCallDescription answer = await lifecycle.PublishCallTrackAsync(call, sfu, mid, Kind, offerSdp, ct)
                .ConfigureAwait(false);
            SetDescriptionResultEnum set = peer.setRemoteDescription(new RTCSessionDescriptionInit
            {
                type = answer.Type == "offer" ? RTCSdpType.offer : RTCSdpType.answer,
                sdp = answer.Sdp
            });
            if (set != SetDescriptionResultEnum.OK)
                throw new IOException("The video answer was rejected.");
            await CallRtc.WaitForConnectionAsync(peer, "video publisher", ct).ConfigureAwait(false);
            outboundKey = await lifecycle.CreateOutboundCallMediaKeyAsync(call, Kind, ct).ConfigureAwait(false);
            source.FrameReady += OnFrame;
            source.Failed += OnSourceFailed;
            await source.StartAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await StopAsync(unpublish: true).ConfigureAwait(false);
            throw;
        }
    }

    private void OnFrame(byte[] i420)
    {
        RTCPeerConnection? peer = publisher;
        CallMediaKey? key = outboundKey;
        if (peer is null || key is null || Volatile.Read(ref stopped) != 0 ||
            peer.connectionState != RTCPeerConnectionState.connected) return;
        if (i420.Length < source.Width * source.Height * 3 / 2) return;
        try
        {
            byte[] encoded = encoder.EncodeVideo(source.Width, source.Height, i420,
                VideoPixelFormatsEnum.I420, VideoCodecsEnum.VP8);
            byte[] protectedFrame = key.Protect(encoded);
            uint duration = (uint)Math.Max(1, 90000 / Math.Max(1, source.FramesPerSecond));
            peer.SendVideo(duration, protectedFrame);
            byte[] bgra = new byte[source.Width * source.Height * 4];
            CallVideoPixels.I420ToBgra(i420, source.Width, source.Height, bgra);
            preview(new CallVideoFrame(CallVideoFrameKind.LocalPreview, source.Width, source.Height, bgra));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceWarning($"Video frame failed ({ex.GetType().Name}: {ex.Message})");
            failed("Video could not be sent.");
        }
    }

    private void OnSourceFailed(Exception exception)
    {
        Trace.TraceWarning($"Video capture stopped ({exception.GetType().Name}: {exception.Message})");
        failed("Video capture stopped.");
    }

    internal async Task StopAndUnpublishAsync(CancellationToken ct)
    {
        await StopAsync(unpublish: false).ConfigureAwait(false);
        try
        {
            await lifecycle.UnpublishCallTrackAsync(call, Kind, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or
            CryptographicException or OperationCanceledException or ObjectDisposedException)
        {
            Trace.TraceWarning($"Video track could not be unpublished ({ex.GetType().Name}).");
        }
    }

    private async Task StopAsync(bool unpublish)
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0) return;
        source.FrameReady -= OnFrame;
        source.Failed -= OnSourceFailed;
        try { await source.StopAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException or OperationCanceledException)
        {
            Trace.TraceWarning($"Video source stop failed ({ex.GetType().Name}).");
        }
        finally { source.Dispose(); }
        RTCPeerConnection? peer = Interlocked.Exchange(ref publisher, null);
        if (peer is not null) peer.close();
        Interlocked.Exchange(ref outboundKey, null)?.Dispose();
        encoder.Dispose();
        if (unpublish)
        {
            try { await lifecycle.UnpublishCallTrackAsync(call, Kind, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or
                CryptographicException or ObjectDisposedException)
            {
                Trace.TraceWarning($"Video track could not be unpublished ({ex.GetType().Name}).");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await StopAsync(unpublish: false).ConfigureAwait(false);
    }
}