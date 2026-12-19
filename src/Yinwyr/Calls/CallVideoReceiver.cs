using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using Vpx.Net;
using Yinwyr.Core.Calls;
using Yinwyr.Core.Identity;

namespace Yinwyr.Calls;

// Subscribes to one remote camera or screen track, authenticates each SFrame
// packet, decodes VP8 and hands display-ready frames to the call UI.
internal sealed class CallVideoReceiver : IAsyncDisposable
{
    private readonly AccountLifecycle lifecycle;
    private readonly DirectCallSession call;
    private readonly SfuSessionInfo sfu;
    private readonly byte[] remoteDeviceId;
    private readonly RTCConfiguration rtcConfiguration;
    private readonly Action<CallVideoFrame> frameReady;
    private readonly Action<string> failed;
    private readonly Func<CancellationToken, Task<SfuSessionInfo>> rotateSession;
    private readonly VP8Codec decoder = new();
    private RTCPeerConnection? receiver;
    private CallMediaKey? inboundKey;
    private int failures;
    private int stopped;
    private int disposed;

    internal CallTrackKind Kind { get; }
    internal string RemotePublishSessionId { get; }

    internal CallVideoReceiver(AccountLifecycle lifecycle, DirectCallSession call, SfuSessionInfo sfu,
        CallTrackKind kind, byte[] remoteDeviceId, string remotePublishSessionId,
        RTCConfiguration rtcConfiguration, Action<CallVideoFrame> frameReady, Action<string> failed,
        Func<CancellationToken, Task<SfuSessionInfo>> rotateSession)
    {
        this.lifecycle = lifecycle;
        this.call = call;
        this.sfu = sfu;
        this.remoteDeviceId = remoteDeviceId.ToArray();
        this.rtcConfiguration = rtcConfiguration;
        this.frameReady = frameReady;
        this.failed = failed;
        this.rotateSession = rotateSession;
        Kind = kind;
        RemotePublishSessionId = remotePublishSessionId;
    }

    internal async Task StartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        inboundKey = await lifecycle.CreateInboundCallMediaKeyAsync(call, remoteDeviceId, Kind, ct).ConfigureAwait(false);
        // Give the remote publisher a moment to put RTP on the wire; the SFU
        // returns an empty-track offer if a remote track has no packets yet.
        await Task.Delay(900, ct).ConfigureAwait(false);
        SfuCallDescription? offer = null;
        SfuSessionInfo activeSfu = sfu;
        int failures = 0;
        var deadline = Stopwatch.StartNew();
        while (offer is null)
        {
            try
            {
                offer = await lifecycle.SubscribeCallTrackAsync(call, activeSfu, RemotePublishSessionId,
                    remoteDeviceId, Kind, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (deadline.Elapsed < TimeSpan.FromSeconds(20) &&
                ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound or HttpStatusCode.BadGateway or
                    HttpStatusCode.ServiceUnavailable or HttpStatusCode.Gone)
            {
                failures++;
                if (failures >= 1)
                    activeSfu = await rotateSession(ct).ConfigureAwait(false);
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }

        var peer = new RTCPeerConnection(rtcConfiguration);
        receiver = peer;
        peer.addTrack(new MediaStreamTrack(decoder.SupportedFormats, MediaStreamStatusEnum.SendRecv));
        peer.OnVideoFrameReceived += OnVideoFrame;
        RTCSdpType type = offer.Type == "offer" ? RTCSdpType.offer : RTCSdpType.answer;
        if (peer.setRemoteDescription(new RTCSessionDescriptionInit { type = type, sdp = offer.Sdp }) != SetDescriptionResultEnum.OK)
            throw new IOException("The video offer was rejected.");
        if (type == RTCSdpType.offer)
        {
            var answer = peer.createAnswer(new RTCAnswerOptions());
            await peer.setLocalDescription(answer).ConfigureAwait(false);
            await lifecycle.RenegotiateCallAsync(call, activeSfu, answer.sdp.ToString(), ct).ConfigureAwait(false);
        }
        await CallRtc.WaitForConnectionAsync(peer, "video receiver", ct).ConfigureAwait(false);
    }

    private void OnVideoFrame(IPEndPoint remoteEndPoint, uint timestamp, byte[] encoded, VideoFormat format)
    {
        CallMediaKey? key = inboundKey;
        if (key is null || Volatile.Read(ref stopped) != 0) return;
        try
        {
            byte[] plain = key.Unprotect(encoded);
            foreach (VideoSample sample in decoder.DecodeVideo(plain, VideoPixelFormatsEnum.Bgr, VideoCodecsEnum.VP8))
            {
                if (sample.Width is 0 or > 4096 || sample.Height is 0 or > 4096) continue;
                int pixels = checked((int)sample.Width * (int)sample.Height);
                if (sample.PixelFormat != VideoPixelFormatsEnum.Bgr || sample.Sample.Length < pixels * 3) continue;
                var bgra = new byte[pixels * 4];
                CallVideoPixels.BgrToBgra(sample.Sample, bgra);
                CallVideoFrameKind kind = Kind == CallTrackKind.Screen
                    ? CallVideoFrameKind.RemoteScreen
                    : CallVideoFrameKind.RemoteCamera;
                frameReady(new CallVideoFrame(kind, (int)sample.Width, (int)sample.Height, bgra));
            }
            failures = 0;
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            // Corrupt or replayed video packets are dropped like audio frames.
            if (++failures >= 100) failed("Video playback failed.");
        }
    }

    private async Task StopAsync()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0) return;
        RTCPeerConnection? peer = Interlocked.Exchange(ref receiver, null);
        if (peer is not null)
        {
            peer.OnVideoFrameReceived -= OnVideoFrame;
            peer.close();
        }
        Interlocked.Exchange(ref inboundKey, null)?.Dispose();
        decoder.Dispose();
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await StopAsync().ConfigureAwait(false);
    }
}