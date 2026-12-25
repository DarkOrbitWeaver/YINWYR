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
    private readonly SemaphoreSlim sfuSessionGate = new(1, 1);
    private readonly SemaphoreSlim videoGate = new(1, 1);
    private readonly CallMediaKeyOwner mediaKeys = new();
    private readonly Dictionary<CallTrackKind, SfuSessionInfo> sfuSessions = [];
    private readonly RTCConfiguration rtcConfiguration = new()
    {
        iceServers = [new RTCIceServer { urls = "stun:stun.cloudflare.com:3478" }],
        bundlePolicy = RTCBundlePolicy.max_bundle
    };

    private readonly AudioEncoder captureEncoder = new(false, true);
    private readonly AudioEncoder playbackEncoder = new(false, true);
    private readonly AudioFormat opusFormat;
    private readonly Func<ICallAudio> createAudio;
    private readonly Func<CallVideoSourceKind, ICallVideoSource?>? createVideoSource;
    private ICallAudio? audio;
    private RTCPeerConnection? publisher;
    private RTCPeerConnection? receiver;
    private CallMediaKey? outboundKey;
    private CallMediaKey? inboundKey;
    private string? subscribedRemoteAudioPublishSessionId;
    private CallVideoPublisher? localVideo;
    private CallVideoReceiver? remoteVideo;
    private CallTrackInfo? remoteVideoTarget;
    private Stopwatch? remoteVideoDetectedAt;
    private CallVideoSourceKind? activeLocalVideoKind;
    private CallTrackKind? activeRemoteVideoKind;
    private Task? monitorTask;
    private CallConnectionState state = CallConnectionState.Connecting;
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
    public event Action? VideoStateChanged;
    public event Action<CallVideoFrame>? VideoFrame;
    public event Action<string>? VideoFailed;

    public CallMediaSession(AccountLifecycle lifecycle, DirectCallSession call, Func<ICallAudio> createAudio,
        Func<CallVideoSourceKind, ICallVideoSource?>? createVideoSource = null)
    {
        this.lifecycle = lifecycle;
        this.call = call;
        this.createAudio = createAudio;
        this.createVideoSource = createVideoSource;
        opusFormat = captureEncoder.SupportedFormats.First(format => format.Codec == AudioCodecsEnum.OPUS);
    }

    public DirectCallSession Call => call;
    public CallConnectionState State => state;
    public bool IsMuted => Volatile.Read(ref muted) != 0;
    public bool IsDeafened => Volatile.Read(ref deafened) != 0;
    public bool CanUseVideo => createVideoSource is not null;
    public bool CanUseScreenShare => createVideoSource is not null;
    public CallVideoSourceKind? ActiveLocalVideoKind => activeLocalVideoKind;
    public CallTrackKind? ActiveRemoteVideoKind => activeRemoteVideoKind;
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
            await RefreshIceServersAsync(linked.Token).ConfigureAwait(false);
            SfuSessionInfo audioSession = await GetSfuSessionAsync(CallTrackKind.Audio, linked.Token).ConfigureAwait(false);
            await StartPublisherAsync(audioSession, linked.Token).ConfigureAwait(false);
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
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            left = await lifecycle.LeaveCallAsync(call.CallId, timeout.Token).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Gone)
        {
            left = true;
        }
        catch (HttpRequestException)
        {
            left = false;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            left = false;
        }
        finally
        {
            // Local capture and the call service must stop even when the network is slow or gone.
            await StopAsync().ConfigureAwait(false);
        }
        return left;
    }

    public async Task SetVideoSourceAsync(CallVideoSourceKind? source, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        await videoGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            CallTrackKind? requestedKind = source switch
            {
                CallVideoSourceKind.Camera => CallTrackKind.Video,
                CallVideoSourceKind.Screen => CallTrackKind.Screen,
                _ => null
            };
            if (localVideo is not null && localVideo.Kind == requestedKind) return;
            await StopLocalVideoAsync(unpublish: true).ConfigureAwait(false);
            if (source is null || requestedKind is null) return;
            if (createVideoSource is null)
                throw new NotSupportedException("Video is unavailable on this device.");
            ICallVideoSource? capture = createVideoSource(source.Value);
            if (capture is null) throw new NotSupportedException("Video capture is unavailable.");
            SfuSessionInfo session = await GetSfuSessionAsync(requestedKind.Value, ct).ConfigureAwait(false);
            CallMediaKey mediaKey = await mediaKeys.GetOutboundAsync(requestedKind.Value,
                token => lifecycle.CreateOutboundCallMediaKeyAsync(call, requestedKind.Value, token), ct).ConfigureAwait(false);
            var video = new CallVideoPublisher(lifecycle, call, session, mediaKey, requestedKind.Value, capture,
                rtcConfiguration, OnVideoFrame, OnLocalVideoFailed);
            try
            {
                await video.StartAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                await video.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            localVideo = video;
            activeLocalVideoKind = source;
            VideoStateChanged?.Invoke();
        }
        finally
        {
            videoGate.Release();
        }
    }

    private async Task RefreshIceServersAsync(CancellationToken ct)
    {
        try
        {
            IReadOnlyList<CallIceServer> fetched = await lifecycle.GetCallIceServersAsync(call, ct).ConfigureAwait(false);
            var list = new List<RTCIceServer>();
            foreach (var server in fetched)
            {
                foreach (string url in server.Urls)
                {
                    if (string.IsNullOrWhiteSpace(url)) continue;
                    list.Add(new RTCIceServer
                    {
                        urls = url,
                        username = server.Username,
                        credential = server.Credential
                    });
                }
            }
            if (list.Count > 0) rtcConfiguration.iceServers = list;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"ICE server fetch fell back to STUN ({ex.GetType().Name}).");
        }
    }

    private async Task<SfuSessionInfo> GetSfuSessionAsync(CallTrackKind kind, CancellationToken ct)
    {
        await sfuSessionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (sfuSessions.TryGetValue(kind, out SfuSessionInfo? existing)) return existing;
            SfuSessionInfo opened = await lifecycle.OpenSfuSessionAsync(call, kind, ct).ConfigureAwait(false);
            sfuSessions[kind] = opened;
            return opened;
        }
        finally
        {
            sfuSessionGate.Release();
        }
    }

    private async Task ForgetSfuSessionAsync(CallTrackKind kind)
    {
        await sfuSessionGate.WaitAsync().ConfigureAwait(false);
        try { sfuSessions.Remove(kind); }
        finally { sfuSessionGate.Release(); }
    }

    private async Task<SfuSessionInfo> RotateReceiveSessionAsync(CallTrackKind kind, CancellationToken ct)
    {
        await sfuSessionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!sfuSessions.TryGetValue(kind, out SfuSessionInfo? existing))
                throw new InvalidOperationException("The call has no SFU session for this track.");
            SfuReceiveSessionInfo rotated = await lifecycle.RotateSfuReceiveSessionAsync(call, kind, ct).ConfigureAwait(false);
            SfuSessionInfo updated = existing with
            {
                ReceiveSessionId = rotated.ReceiveSessionId,
                ExpiresAtUnixSeconds = rotated.ExpiresAtUnixSeconds
            };
            sfuSessions[kind] = updated;
            return updated;
        }
        finally
        {
            sfuSessionGate.Release();
        }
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
        string mid = CallRtc.ExtractMid(offerSdp, "audio");
        SfuCallDescription answer = await lifecycle.PublishCallTrackAsync(call, sessionInfo, mid,
            CallTrackKind.Audio, offerSdp, ct).ConfigureAwait(false);
        SetDescriptionResultEnum set = peer.setRemoteDescription(new RTCSessionDescriptionInit
        {
            type = answer.Type == "offer" ? RTCSdpType.offer : RTCSdpType.answer,
            sdp = answer.Sdp
        });
        if (set != SetDescriptionResultEnum.OK)
            throw new IOException("The call media answer was rejected.");

        await CallRtc.WaitForConnectionAsync(peer, "publisher", ct).ConfigureAwait(false);
        outboundKey = await mediaKeys.GetOutboundAsync(CallTrackKind.Audio,
            token => lifecycle.CreateOutboundCallMediaKeyAsync(call, CallTrackKind.Audio, token), ct).ConfigureAwait(false);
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

                    CallParticipant? remote = snapshot.Participants.FirstOrDefault(participant =>
                        participant.AccountId.AsSpan().SequenceEqual(call.PeerAccountId));
                    CallTrackInfo? remoteAudio = remote?.Tracks.FirstOrDefault(track => track.Kind == CallTrackKind.Audio);
                    if (receiver is not null && remoteAudio is not null &&
                        !string.Equals(subscribedRemoteAudioPublishSessionId, remoteAudio.PublishSessionId, StringComparison.Ordinal))
                        await ResetAudioReceiverAsync().ConfigureAwait(false);
                    if (receiver is null && remote is not null && remoteAudio is not null)
                    {
                        SetState(CallConnectionState.Connecting);
                        await EnsureSubscribedAsync(remote, remoteAudio, ct).ConfigureAwait(false);
                    }
                    else if (receiver is not null && remote is null)
                    {
                        await FinishEndedAsync().ConfigureAwait(false);
                        return;
                    }
                    await UpdateRemoteVideoAsync(remote, ct).ConfigureAwait(false);
                    delay = state == CallConnectionState.Connected && remoteVideoTarget is null ? 2000 : 500;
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
                    Trace.TraceWarning($"Call monitor error ({ex.GetType().Name})");
                    if (!ct.IsCancellationRequested && state is not (CallConnectionState.Ended or CallConnectionState.Failed))
                        SetState(CallConnectionState.Reconnecting);
                    delay = 1000;
                }
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task EnsureSubscribedAsync(CallParticipant remote, CallTrackInfo audioTrack, CancellationToken ct)
    {
        await subscribeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (receiver is not null) return;
            SfuSessionInfo audioSession = await GetSfuSessionAsync(CallTrackKind.Audio, ct).ConfigureAwait(false);
            CallMediaKey key = await mediaKeys.GetInboundAsync(remote.DeviceId, CallTrackKind.Audio,
                token => lifecycle.CreateInboundCallMediaKeyAsync(call, remote.DeviceId, CallTrackKind.Audio, token), ct)
                .ConfigureAwait(false);
            inboundKey = key;
            RTCPeerConnection? peer = null;
            try
            {
                // The SFU track row appears before the remote publisher finishes ICE
                // and starts capture. Let RTP warm up before asking for the remote track.
                await Task.Delay(700, ct).ConfigureAwait(false);
                SfuCallDescription? offer = null;
                int failures = 0;
                var deadline = Stopwatch.StartNew();
                while (offer is null)
                {
                    try
                    {
                        offer = await lifecycle.SubscribeCallTrackAsync(call, audioSession, audioTrack.PublishSessionId,
                            remote.DeviceId, CallTrackKind.Audio, ct).ConfigureAwait(false);
                    }
                    catch (HttpRequestException ex) when (deadline.Elapsed < TimeSpan.FromSeconds(20) &&
                        IsRetryableSubscribe(ex.StatusCode))
                    {
                        Trace.TraceWarning($"Audio subscribe retry ({(int)ex.StatusCode!.Value}).");
                        failures++;
                        if (failures >= 1)
                            audioSession = await RotateReceiveSessionAsync(CallTrackKind.Audio, ct).ConfigureAwait(false);
                        await Task.Delay(500, ct).ConfigureAwait(false);
                    }
                }

                peer = new RTCPeerConnection(rtcConfiguration);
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
                    await lifecycle.RenegotiateCallAsync(call, audioSession, answer.sdp.ToString(), ct).ConfigureAwait(false);
                }
                await CallRtc.WaitForConnectionAsync(peer, "receiver", ct).ConfigureAwait(false);
                subscribedRemoteAudioPublishSessionId = audioTrack.PublishSessionId;
                if (publisher?.connectionState == RTCPeerConnectionState.connected)
                    SetState(CallConnectionState.Connected);
            }
            catch
            {
                if (peer is not null)
                {
                    peer.OnAudioFrameReceived -= OnRemoteAudioFrame;
                    peer.onconnectionstatechange -= OnReceiverConnectionChanged;
                    peer.close();
                    if (ReferenceEquals(receiver, peer)) receiver = null;
                }
                throw;
            }
        }
        finally
        {
            subscribeGate.Release();
        }
    }
    private Task ResetAudioReceiverAsync()
    {
        RTCPeerConnection? peer = Interlocked.Exchange(ref receiver, null);
        if (peer is not null)
        {
            peer.OnAudioFrameReceived -= OnRemoteAudioFrame;
            peer.onconnectionstatechange -= OnReceiverConnectionChanged;
            peer.close();
        }
        subscribedRemoteAudioPublishSessionId = null;
        return Task.CompletedTask;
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

    private async Task UpdateRemoteVideoAsync(CallParticipant? remote, CancellationToken ct)
    {
        CallTrackInfo? target = null;
        if (remote is not null)
        {
            target = remote.Tracks.FirstOrDefault(track => track.Kind == CallTrackKind.Screen)
                ?? remote.Tracks.FirstOrDefault(track => track.Kind == CallTrackKind.Video);
        }
        if (target is null)
        {
            await StopRemoteVideoAsync().ConfigureAwait(false);
            return;
        }
        if (remoteVideo is not null && remoteVideo.Kind == target.Kind &&
            string.Equals(remoteVideo.RemotePublishSessionId, target.PublishSessionId, StringComparison.Ordinal))
            return;
        if (remoteVideo is not null)
            await StopRemoteVideoAsync().ConfigureAwait(false);
        if (remoteVideoTarget != target)
        {
            remoteVideoTarget = target;
            remoteVideoDetectedAt = Stopwatch.StartNew();
        }
        if (remoteVideoDetectedAt is null || remoteVideoDetectedAt.Elapsed < TimeSpan.FromMilliseconds(700))
            return;
        CallVideoReceiver? next = null;
        try
        {
            SfuSessionInfo session = await GetSfuSessionAsync(target.Kind, ct).ConfigureAwait(false);
            CallMediaKey mediaKey = await mediaKeys.GetInboundAsync(remote!.DeviceId, target.Kind,
                token => lifecycle.CreateInboundCallMediaKeyAsync(call, remote.DeviceId, target.Kind, token), ct)
                .ConfigureAwait(false);
            next = new CallVideoReceiver(lifecycle, call, session, mediaKey, target.Kind, remote.DeviceId,
                target.PublishSessionId, rtcConfiguration, OnVideoFrame, OnRemoteVideoFailed,
                token => RotateReceiveSessionAsync(target.Kind, token));
            await next.StartAsync(ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                await next.DisposeAsync().ConfigureAwait(false);
                return;
            }
            remoteVideo = next;
            next = null;
            remoteVideoTarget = null;
            remoteVideoDetectedAt = null;
            if (activeRemoteVideoKind != target.Kind)
            {
                activeRemoteVideoKind = target.Kind;
                VideoStateChanged?.Invoke();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (next is not null) await next.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound or
            HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable)
        {
            if (next is not null) await next.DisposeAsync().ConfigureAwait(false);
            if (remoteVideoDetectedAt is not null && remoteVideoDetectedAt.Elapsed > TimeSpan.FromSeconds(20))
            {
                remoteVideoTarget = null;
                remoteVideoDetectedAt = null;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or CryptographicException)
        {
            if (next is not null) await next.DisposeAsync().ConfigureAwait(false);
            if (remoteVideoDetectedAt is not null && remoteVideoDetectedAt.Elapsed > TimeSpan.FromSeconds(20))
            {
                remoteVideoTarget = null;
                remoteVideoDetectedAt = null;
            }
            Trace.TraceWarning($"Remote video setup failed ({ex.GetType().Name}).");
        }
    }

    private async Task StopRemoteVideoAsync()
    {
        remoteVideoTarget = null;
        remoteVideoDetectedAt = null;
        CallVideoReceiver? current = Interlocked.Exchange(ref remoteVideo, null);
        if (current is not null)
            await current.DisposeAsync().ConfigureAwait(false);
        if (activeRemoteVideoKind is not null)
        {
            activeRemoteVideoKind = null;
            VideoStateChanged?.Invoke();
        }
    }

    private async Task StopLocalVideoAsync(bool unpublish)
    {
        CallVideoPublisher? current = Interlocked.Exchange(ref localVideo, null);
        if (current is null) return;
        CallTrackKind kind = current.Kind;
        activeLocalVideoKind = null;
        try
        {
            if (unpublish) await current.StopAndUnpublishAsync(CancellationToken.None).ConfigureAwait(false);
            else await current.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (unpublish) await ForgetSfuSessionAsync(kind).ConfigureAwait(false);
            VideoStateChanged?.Invoke();
        }
    }

    private void OnVideoFrame(CallVideoFrame frame) => VideoFrame?.Invoke(frame);

    private void OnLocalVideoFailed(string message)
    {
        if (lifetime.IsCancellationRequested) return;
        _ = Task.Run(async () =>
        {
            await videoGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await StopLocalVideoAsync(unpublish: true).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or
                CryptographicException or ObjectDisposedException)
            {
                Trace.TraceWarning($"Video stop failed ({ex.GetType().Name}).");
            }
            finally
            {
                videoGate.Release();
            }
            VideoFailed?.Invoke(message);
        });
    }

    private void OnRemoteVideoFailed(string message)
    {
        if (lifetime.IsCancellationRequested) return;
        remoteVideoTarget = null;
        remoteVideoDetectedAt = null;
        _ = Task.Run(async () =>
        {
            bool acquired = false;
            bool cleared = false;
            try
            {
                await videoGate.WaitAsync().ConfigureAwait(false);
                acquired = true;
                CallVideoReceiver? current = Interlocked.Exchange(ref remoteVideo, null);
                if (current is not null) await current.DisposeAsync().ConfigureAwait(false);
                if (activeRemoteVideoKind is not null)
                {
                    activeRemoteVideoKind = null;
                    cleared = true;
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
            {
                Trace.TraceWarning($"Video stop failed ({ex.GetType().Name}).");
            }
            finally
            {
                if (acquired) videoGate.Release();
            }
            if (cleared) VideoStateChanged?.Invoke();
            VideoFailed?.Invoke(message);
        });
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

    private static bool IsRetryableSubscribe(System.Net.HttpStatusCode? status) =>
        status is HttpStatusCode.Conflict or HttpStatusCode.NotFound or HttpStatusCode.BadGateway or
            HttpStatusCode.ServiceUnavailable or HttpStatusCode.Gone;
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
        // A monitor failure is reported elsewhere; local audio must still tear down.
        try { await monitor.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (Exception) { }
        await TeardownMediaAsync().ConfigureAwait(false);
    }

    private async Task TeardownMediaAsync()
    {
        try { await StopLocalVideoAsync(unpublish: false).ConfigureAwait(false); }
        catch (Exception ex) { Trace.TraceWarning($"Local video stop failed ({ex.GetType().Name})."); }
        try { await StopRemoteVideoAsync().ConfigureAwait(false); }
        catch (Exception ex) { Trace.TraceWarning($"Remote video stop failed ({ex.GetType().Name})."); }

        ICallAudio? device = Interlocked.Exchange(ref audio, null);
        if (device is not null)
        {
            device.FrameCaptured -= OnCapturedFrame;
            device.Failed -= OnAudioDeviceFailed;
            try { await device.StopAsync().ConfigureAwait(false); }
            catch (Exception ex) { Trace.TraceWarning($"Call audio stop failed ({ex.GetType().Name})."); }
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
        await mediaKeys.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await StopAsync().ConfigureAwait(false);
        captureEncoder.Dispose();
        playbackEncoder.Dispose();
        lifetime.Dispose();
        subscribeGate.Dispose();
        sfuSessionGate.Dispose();
        videoGate.Dispose();
    }
}
