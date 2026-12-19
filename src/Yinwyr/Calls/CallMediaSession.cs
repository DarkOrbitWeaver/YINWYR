using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using SIPSorcery.Net;
using SIPSorcery.Media;
using SIPSorceryMedia.Abstractions;
using Yinwyr.Core.Calls;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Platform;

namespace Yinwyr.Calls;

// One direct-call media endpoint. Publishing and receiving use separate SFU
// sessions because the staging SFU accepts same-connection publish/subscribe
// but does not deliver media after the resulting renegotiation.
public sealed class CallMediaSession : ICallMedia
{
    private readonly AccountLifecycle lifecycle;
    private readonly DirectCallSession call;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim subscribeGate = new(1, 1);
    private readonly RTCConfiguration rtcConfiguration = new()
    {
        iceServers = [new RTCIceServer { urls = "stun:stun.cloudflare.com:3478" }],
        bundlePolicy = RTCBundlePolicy.max_bundle
    };

    private readonly AudioEncoder captureEncoder = new(false, true);
    private readonly AudioEncoder playbackEncoder = new(false, true);
    private readonly AudioFormat opusFormat;
    private readonly Func<ICallAudio> createAudio;
    private ICallAudio? audio;
    private RTCPeerConnection? publisher;
    private RTCPeerConnection? receiver;
    private CallMediaKey? outboundKey;
    private CallMediaKey? inboundKey;
    private SfuSessionInfo? sfu;
    private Task? monitorTask;
    private CallConnectionState state = CallConnectionState.Connecting;
    private byte[]? remoteDeviceId;
    private int transmitFrames;
    private int receiveFrames;
    private int decryptFailures;
    private int started;
    private int stopped;
    private int disposed;
    private int muted;
    private int deafened;

    public event Action<CallConnectionState>? StateChanged;
    public event Action<string>? Failed;

    public CallMediaSession(AccountLifecycle lifecycle, DirectCallSession call, Func<ICallAudio> createAudio)
    {
        this.lifecycle = lifecycle;
        this.call = call;
        this.createAudio = createAudio;
        opusFormat = captureEncoder.SupportedFormats.First(format => format.Codec == AudioCodecsEnum.OPUS);
    }

    public DirectCallSession Call => call;
    public CallConnectionState State => state;
    public bool IsMuted => Volatile.Read(ref muted) != 0;
    public bool IsDeafened => Volatile.Read(ref deafened) != 0;
    public int TransmitFrames => Volatile.Read(ref transmitFrames);
    public int ReceiveFrames => Volatile.Read(ref receiveFrames);
    public int DecryptFailures => Volatile.Read(ref decryptFailures);
#if DEBUG
    public int DebugTransmitFrames => TransmitFrames;
    public int DebugReceiveFrames => ReceiveFrames;
    public int DebugDecryptFailures => DecryptFailures;
#endif

    public void SetMuted(bool value)
    {
        Volatile.Write(ref muted, value ? 1 : 0);
        audio?.SetMuted(value);
    }

    public void SetDeafened(bool value)
    {
        Volatile.Write(ref deafened, value ? 1 : 0);
        if (value) audio?.ClearPlayback();
    }

    public async Task StartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (Interlocked.Exchange(ref started, 1) != 0)
            throw new InvalidOperationException("Call already started.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        try
        {
            sfu = await lifecycle.OpenSfuSessionAsync(call, linked.Token).ConfigureAwait(false);
            await StartPublisherAsync(sfu, linked.Token).ConfigureAwait(false);
            SetState(call.Snapshot.Phase == CallPhase.Ringing && call.IsCaller
                ? CallConnectionState.Ringing
                : CallConnectionState.Connecting);
            monitorTask = Task.Run(() => MonitorAsync(lifetime.Token));
        }
        catch
        {
            await StopAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<bool> HangUpAsync()
    {
        bool left = true;
        try
        {
            left = await lifecycle.LeaveCallAsync(call.CallId).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Gone)
        {
            left = true;
        }
        catch (HttpRequestException)
        {
            left = false;
        }
        await StopAsync().ConfigureAwait(false);
        return left;
    }

    private async Task StartPublisherAsync(SfuSessionInfo sessionInfo, CancellationToken ct)
    {
        var peer = new RTCPeerConnection(rtcConfiguration);
        publisher = peer;
        peer.addTrack(new MediaStreamTrack(captureEncoder.SupportedFormats, MediaStreamStatusEnum.SendRecv));
        peer.onconnectionstatechange += OnPublisherConnectionChanged;
        var offer = peer.createOffer();
        await peer.setLocalDescription(offer).ConfigureAwait(false);
        string offerSdp = offer.sdp.ToString();
        string mid = ExtractFirstAudioMid(offerSdp);
        SfuCallDescription answer = await lifecycle.PublishCallTrackAsync(call, sessionInfo, mid,
            CallTrackKind.Audio, offerSdp, ct).ConfigureAwait(false);
        SetDescriptionResultEnum set = peer.setRemoteDescription(new RTCSessionDescriptionInit
        {
            type = answer.Type == "offer" ? RTCSdpType.offer : RTCSdpType.answer,
            sdp = answer.Sdp
        });
        if (set != SetDescriptionResultEnum.OK)
            throw new IOException("The call media answer was rejected.");

        await WaitForConnectionAsync(peer, "publisher", ct).ConfigureAwait(false);
        outboundKey = await lifecycle.CreateOutboundCallMediaKeyAsync(call, CallTrackKind.Audio, ct).ConfigureAwait(false);
        var device = createAudio();
        device.SetMuted(IsMuted);
        audio = device;
        device.FrameCaptured += OnCapturedFrame;
        device.Failed += OnAudioDeviceFailed;
        await device.StartAsync(ct).ConfigureAwait(false);
    }

    private void OnCapturedFrame(short[] pcm)
    {
        RTCPeerConnection? peer = publisher;
        CallMediaKey? key = outboundKey;
        if (peer is null || key is null || peer.connectionState != RTCPeerConnectionState.connected) return;
        try
        {
            byte[] opus = captureEncoder.EncodeAudio(pcm, opusFormat);
            byte[] protectedFrame = key.Protect(opus);
            peer.SendAudio(CallAudioFormat.FrameRtpUnits, protectedFrame);
            Interlocked.Increment(ref transmitFrames);
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidOperationException or ObjectDisposedException)
        {
            RaiseFailed("Audio could not be sent.");
        }
    }

    private async Task MonitorAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int delay;
                try
                {
                    if (!await lifecycle.IsCallEpochCurrentAsync(call, ct).ConfigureAwait(false))
                    {
                        SetState(CallConnectionState.Failed);
                        Failed?.Invoke("Conversation membership changed. Rebuild the call.");
                        await TeardownMediaAsync().ConfigureAwait(false);
                        return;
                    }
                    CallSnapshot snapshot = await lifecycle.RefreshCallStateAsync(call, ct).ConfigureAwait(false);
                    if (snapshot.Phase == CallPhase.Ended)
                    {
                        await FinishEndedAsync().ConfigureAwait(false);
                        return;
                    }

                    CallParticipant? remote = receiver is null
                        ? snapshot.Participants.FirstOrDefault(participant =>
                            participant.AccountId.AsSpan().SequenceEqual(call.PeerAccountId) &&
                            participant.SfuSessionId.Length > 0)
                        : null;
                    if (receiver is null && remote is not null)
                    {
                        SetState(CallConnectionState.Connecting);
                        await EnsureSubscribedAsync(remote, ct).ConfigureAwait(false);
                    }
                    else if (receiver is not null &&
                             snapshot.Participants.All(participant => !participant.AccountId.AsSpan().SequenceEqual(call.PeerAccountId)))
                    {
                        await FinishEndedAsync().ConfigureAwait(false);
                        return;
                    }
                    delay = state == CallConnectionState.Connected ? 2000 : 500;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Gone)
                {
                    await FinishEndedAsync().ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or WebSocketException or
                    InvalidOperationException or InvalidDataException or CryptographicException or OperationCanceledException)
                {
                    if (!ct.IsCancellationRequested && state is not (CallConnectionState.Ended or CallConnectionState.Failed))
                        SetState(CallConnectionState.Reconnecting);
                    delay = 1000;
                }
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task EnsureSubscribedAsync(CallParticipant remote, CancellationToken ct)
    {
        await subscribeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (receiver is not null || sfu is null) return;
            remoteDeviceId = remote.DeviceId.ToArray();
            inboundKey = await lifecycle.CreateInboundCallMediaKeyAsync(call, remote.DeviceId,
                CallTrackKind.Audio, ct).ConfigureAwait(false);
            // The SFU track row is visible before the remote publisher finishes ICE
            // and starts capture. Let RTP warm up before asking for the remote track.
            await Task.Delay(500, ct).ConfigureAwait(false);
            SfuCallDescription? offer = null;
            var deadline = Stopwatch.StartNew();
            while (offer is null)
            {
                try
                {
                    offer = await lifecycle.SubscribeCallTrackAsync(call, sfu, remote.SfuSessionId,
                        remote.DeviceId, CallTrackKind.Audio, ct).ConfigureAwait(false);
                }
                catch (HttpRequestException ex) when (deadline.Elapsed < TimeSpan.FromSeconds(15) &&
                    ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound or HttpStatusCode.BadGateway)
                {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                }
            }

            var peer = new RTCPeerConnection(rtcConfiguration);
            receiver = peer;
            peer.addTrack(new MediaStreamTrack(playbackEncoder.SupportedFormats, MediaStreamStatusEnum.SendRecv));
            peer.OnAudioFrameReceived += OnRemoteAudioFrame;
            peer.onconnectionstatechange += OnReceiverConnectionChanged;
            var type = offer.Type == "offer" ? RTCSdpType.offer : RTCSdpType.answer;
            SetDescriptionResultEnum set = peer.setRemoteDescription(new RTCSessionDescriptionInit
            {
                type = type,
                sdp = offer.Sdp
            });
            if (set != SetDescriptionResultEnum.OK)
                throw new IOException("The receive media offer was rejected.");
            if (type == RTCSdpType.offer)
            {
                var answer = peer.createAnswer(new RTCAnswerOptions());
                await peer.setLocalDescription(answer).ConfigureAwait(false);
                await lifecycle.RenegotiateCallAsync(call, sfu, answer.sdp.ToString(), ct).ConfigureAwait(false);
            }
            await WaitForConnectionAsync(peer, "receiver", ct).ConfigureAwait(false);
            if (publisher?.connectionState == RTCPeerConnectionState.connected)
                SetState(CallConnectionState.Connected);
        }
        finally
        {
            subscribeGate.Release();
        }
    }

    private void OnRemoteAudioFrame(EncodedAudioFrame frame)
    {
        CallMediaKey? key = inboundKey;
        ICallAudio? device = audio;
        if (key is null || device is null) return;
        try
        {
            byte[] opus = key.Unprotect(frame.EncodedAudio);
            Interlocked.Increment(ref receiveFrames);
            if (IsDeafened) return;
            short[] pcm = playbackEncoder.DecodeAudio(opus, opusFormat);
            device.EnqueuePlayback(pcm);
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidDataException or InvalidOperationException)
        {
            // Invalid media frames are dropped by design; the counter stays available for qualification.
            Interlocked.Increment(ref decryptFailures);
        }
    }

    private void OnPublisherConnectionChanged(RTCPeerConnectionState connection)
    {
        if (connection == RTCPeerConnectionState.failed || connection == RTCPeerConnectionState.disconnected)
            SetState(CallConnectionState.Reconnecting);
        else if (connection == RTCPeerConnectionState.connected &&
                 receiver?.connectionState == RTCPeerConnectionState.connected)
            SetState(CallConnectionState.Connected);
    }

    private void OnReceiverConnectionChanged(RTCPeerConnectionState connection)
    {
        if (connection == RTCPeerConnectionState.failed || connection == RTCPeerConnectionState.disconnected)
            SetState(CallConnectionState.Reconnecting);
        else if (connection == RTCPeerConnectionState.connected &&
                 publisher?.connectionState == RTCPeerConnectionState.connected)
            SetState(CallConnectionState.Connected);
    }

    private void OnAudioDeviceFailed(Exception exception)
    {
        RaiseFailed("Call audio stopped.");
    }

    private void RaiseFailed(string message)
    {
        SetState(CallConnectionState.Failed);
        Failed?.Invoke(message);
    }

    private async Task FinishEndedAsync()
    {
        SetState(CallConnectionState.Ended);
        await TeardownMediaAsync().ConfigureAwait(false);
    }

    private static async Task WaitForConnectionAsync(RTCPeerConnection peer, string role, CancellationToken ct)
    {
        var timeout = Stopwatch.StartNew();
        while (peer.connectionState is not (RTCPeerConnectionState.connected or
               RTCPeerConnectionState.failed or RTCPeerConnectionState.closed))
        {
            if (timeout.Elapsed > TimeSpan.FromSeconds(15))
                throw new IOException($"The call {role} connection timed out.");
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
        if (peer.connectionState != RTCPeerConnectionState.connected)
            throw new IOException($"The call {role} connection failed.");
    }

    private static string ExtractFirstAudioMid(string sdp)
    {
        bool audio = false;
        foreach (string line in sdp.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith("m=", StringComparison.Ordinal))
            {
                if (audio) break;
                audio = trimmed.StartsWith("m=audio ", StringComparison.Ordinal);
                continue;
            }
            if (audio && trimmed.StartsWith("a=mid:", StringComparison.Ordinal))
            {
                string mid = trimmed[6..].Trim();
                if (mid.Length is > 0 and <= 32) return mid;
                break;
            }
        }
        throw new InvalidDataException("The call offer has no audio media ID.");
    }

    private void SetState(CallConnectionState next)
    {
        if (state == next) return;
        state = next;
        StateChanged?.Invoke(next);
    }

    public Task StopAsync()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0) return Task.CompletedTask;
        return StopCoreAsync();
    }

    private async Task StopCoreAsync()
    {
        lifetime.Cancel();
        Task monitor = monitorTask ?? Task.CompletedTask;
        try { await monitor.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        await TeardownMediaAsync().ConfigureAwait(false);
    }

    private async Task TeardownMediaAsync()
    {
        ICallAudio? device = Interlocked.Exchange(ref audio, null);
        if (device is not null)
        {
            device.FrameCaptured -= OnCapturedFrame;
            device.Failed -= OnAudioDeviceFailed;
            await device.StopAsync().ConfigureAwait(false);
            device.Dispose();
        }
        RTCPeerConnection? publishPeer = Interlocked.Exchange(ref publisher, null);
        RTCPeerConnection? receivePeer = Interlocked.Exchange(ref receiver, null);
        if (publishPeer is not null)
        {
            publishPeer.onconnectionstatechange -= OnPublisherConnectionChanged;
            publishPeer.close();
        }
        if (receivePeer is not null)
        {
            receivePeer.OnAudioFrameReceived -= OnRemoteAudioFrame;
            receivePeer.onconnectionstatechange -= OnReceiverConnectionChanged;
            receivePeer.close();
        }
        Interlocked.Exchange(ref outboundKey, null)?.Dispose();
        Interlocked.Exchange(ref inboundKey, null)?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await StopAsync().ConfigureAwait(false);
        captureEncoder.Dispose();
        playbackEncoder.Dispose();
        lifetime.Dispose();
        subscribeGate.Dispose();
    }
}
