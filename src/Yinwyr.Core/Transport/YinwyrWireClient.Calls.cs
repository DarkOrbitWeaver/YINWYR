using Yinwyr.Core.Calls;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Transport;

public sealed partial class YinwyrWireClient
{
    public async Task<CallSnapshot> OpenCallAsync(byte[] callId, byte[] contextHash,
        IReadOnlyList<byte[]> inviteeAccountIds, CancellationToken ct = default)
    {
        if (callId.Length != 32 || contextHash.Length != 32)
            throw new ArgumentException("Call ID and context hash must be 32 bytes.");
        if (inviteeAccountIds.Count is < 1 or > 32)
            throw new ArgumentOutOfRangeException(nameof(inviteeAccountIds));

        using var writer = new CborCanonicalWriter(256);
        writer.WriteMapHeader(3);
        writer.WriteUInt(1); writer.WriteBytes(callId);
        writer.WriteUInt(2); writer.WriteBytes(contextHash);
        writer.WriteUInt(3); writer.WriteArrayHeader(inviteeAccountIds.Count);
        foreach (byte[] accountId in inviteeAccountIds)
        {
            if (accountId.Length != 32) throw new ArgumentException("Invitee account ID must be 32 bytes.");
            writer.WriteBytes(accountId);
        }
        byte[] response = await SendCallRequestAsync("open", writer.ToArray(), 65_536, ct).ConfigureAwait(false);
        return ParseCallSnapshot(response, callId, contextHash);
    }

    public async Task<IReadOnlyList<PendingCall>> ListPendingCallsAsync(CancellationToken ct = default)
    {
        using var writer = new CborCanonicalWriter(8);
        writer.WriteMapHeader(0);
        byte[] response = await SendCallRequestAsync("pending", writer.ToArray(), 131_072, ct).ConfigureAwait(false);
        var reader = new CborCanonicalReader(response);
        int count = reader.ReadArrayHeader(16);
        var calls = new List<PendingCall>(count);
        for (int i = 0; i < count; i++)
        {
            if (reader.ReadMapHeader(6) != 6) throw new InvalidDataException("Invalid pending call map.");
            byte[]? previousKey = null;
            ReadCallKey(ref reader, 1, ref previousKey); byte[] callId = reader.ReadBytes(32).ToArray();
            ReadCallKey(ref reader, 2, ref previousKey); byte[] context = reader.ReadBytes(32).ToArray();
            ReadCallKey(ref reader, 3, ref previousKey); byte[] callerAccount = reader.ReadBytes(32).ToArray();
            ReadCallKey(ref reader, 4, ref previousKey); byte[] callerDevice = reader.ReadBytes(16).ToArray();
            ReadCallKey(ref reader, 5, ref previousKey); long created = reader.ReadInt64();
            ReadCallKey(ref reader, 6, ref previousKey); long expires = reader.ReadInt64();
            if (created < 0 || expires <= created) throw new InvalidDataException("Invalid pending call lifetime.");
            calls.Add(new PendingCall(callId, context, callerAccount, callerDevice, created, expires));
        }
        reader.EnsureConsumed();
        return calls;
    }

    public async Task<CallSnapshot> JoinCallAsync(byte[] callId, byte[] expectedContextHash, CancellationToken ct = default)
    {
        byte[] response = await SendCallRequestAsync("join", CallOnly(callId), 65_536, ct).ConfigureAwait(false);
        return ParseCallSnapshot(response, callId, expectedContextHash);
    }

    public async Task<CallSnapshot> GetCallStateAsync(byte[] callId, byte[] expectedContextHash, CancellationToken ct = default)
    {
        byte[] response = await SendCallRequestAsync("state", CallOnly(callId), 65_536, ct).ConfigureAwait(false);
        return ParseCallSnapshot(response, callId, expectedContextHash);
    }

    public async Task DeclineCallAsync(byte[] callId, CancellationToken ct = default)
    {
        byte[] response = await SendCallRequestAsync("decline", CallOnly(callId), 1024, ct).ConfigureAwait(false);
        ParseAck(response);
    }

    public async Task LeaveCallAsync(byte[] callId, CancellationToken ct = default)
    {
        byte[] response = await SendCallRequestAsync("leave", CallOnly(callId), 1024, ct).ConfigureAwait(false);
        ParseAck(response);
    }

    public async Task<SfuSessionInfo> OpenSfuSessionAsync(byte[] callId, CallTrackKind track, CancellationToken ct = default)
    {
        ValidateCallTrack(track);
        using var writer = new CborCanonicalWriter(16);
        writer.WriteMapHeader(2);
        writer.WriteUInt(1); writer.WriteBytes(callId);
        writer.WriteUInt(2); writer.WriteInt((int)track);
        byte[] response = await SendCallRequestAsync("sfu/session", writer.ToArray(), 4096, ct).ConfigureAwait(false);
        var reader = new CborCanonicalReader(response);
        if (reader.ReadMapHeader(3) != 3) throw new InvalidDataException("Invalid SFU session response.");
        byte[]? previousKey = null;
        ReadCallKey(ref reader, 1, ref previousKey); string publishSessionId = reader.ReadText(128);
        ReadCallKey(ref reader, 2, ref previousKey); string receiveSessionId = reader.ReadText(128);
        ReadCallKey(ref reader, 3, ref previousKey); long expires = reader.ReadInt64();
        reader.EnsureConsumed();
        if (publishSessionId.Length is < 8 or > 128 || receiveSessionId.Length is < 8 or > 128 || expires < 0)
            throw new InvalidDataException("Invalid SFU session.");
        return new SfuSessionInfo(publishSessionId, receiveSessionId, expires);
    }

    public async Task<SfuCallDescription> PublishCallTrackAsync(byte[] callId, string sessionId, string mid,
        CallTrackKind track, string offerSdp, CancellationToken ct = default)
    {
        ValidateCallTrack(track);
        ValidateShortText(sessionId, 128, nameof(sessionId));
        ValidateShortText(mid, 32, nameof(mid));
        ValidateSdp(offerSdp, nameof(offerSdp));

        using var writer = new CborCanonicalWriter(16 + offerSdp.Length);
        writer.WriteMapHeader(5);
        writer.WriteUInt(1); writer.WriteBytes(callId);
        writer.WriteUInt(2); writer.WriteText(sessionId);
        writer.WriteUInt(3); writer.WriteText(mid);
        writer.WriteUInt(4); writer.WriteInt((int)track);
        writer.WriteUInt(5); writer.WriteText(offerSdp);
        byte[] response = await SendCallRequestAsync("sfu/publish", writer.ToArray(), 131_072, ct).ConfigureAwait(false);
        return ParseSfuDescription(response, includeTrackName: true);
    }

    public async Task<SfuCallDescription> SubscribeCallTrackAsync(byte[] callId, string sessionId,
        string remoteSessionId, byte[] remoteDeviceId, CallTrackKind track, CancellationToken ct = default)
    {
        ValidateCallTrack(track);
        if (remoteDeviceId.Length != 16) throw new ArgumentException("Remote device ID must be 16 bytes.", nameof(remoteDeviceId));
        ValidateShortText(sessionId, 128, nameof(sessionId));
        ValidateShortText(remoteSessionId, 128, nameof(remoteSessionId));

        using var writer = new CborCanonicalWriter(128);
        writer.WriteMapHeader(5);
        writer.WriteUInt(1); writer.WriteBytes(callId);
        writer.WriteUInt(2); writer.WriteText(sessionId);
        writer.WriteUInt(3); writer.WriteText(remoteSessionId);
        writer.WriteUInt(4); writer.WriteBytes(remoteDeviceId);
        writer.WriteUInt(5); writer.WriteInt((int)track);
        byte[] response = await SendCallRequestAsync("sfu/subscribe", writer.ToArray(), 131_072, ct).ConfigureAwait(false);
        return ParseSfuDescription(response, includeTrackName: false);
    }

    public async Task<SfuReceiveSessionInfo> RotateSfuReceiveSessionAsync(byte[] callId, CallTrackKind track,
        CancellationToken ct = default)
    {
        ValidateCallTrack(track);
        using var writer = new CborCanonicalWriter(16);
        writer.WriteMapHeader(2);
        writer.WriteUInt(1); writer.WriteBytes(callId);
        writer.WriteUInt(2); writer.WriteInt((int)track);
        byte[] response = await SendCallRequestAsync("sfu/rotate-receive", writer.ToArray(), 4096, ct).ConfigureAwait(false);
        var reader = new CborCanonicalReader(response);
        if (reader.ReadMapHeader(2) != 2) throw new InvalidDataException("Invalid SFU receive session response.");
        byte[]? previousKey = null;
        ReadCallKey(ref reader, 1, ref previousKey); string receiveSessionId = reader.ReadText(128);
        ReadCallKey(ref reader, 2, ref previousKey); long expires = reader.ReadInt64();
        reader.EnsureConsumed();
        if (receiveSessionId.Length is < 8 or > 128 || expires < 0)
            throw new InvalidDataException("Invalid SFU receive session.");
        return new SfuReceiveSessionInfo(receiveSessionId, expires);
    }
    public async Task UnpublishCallTrackAsync(byte[] callId, CallTrackKind track, CancellationToken ct = default)
    {
        if (track is not (CallTrackKind.Video or CallTrackKind.Screen))
            throw new ArgumentOutOfRangeException(nameof(track));
        using var writer = new CborCanonicalWriter(16);
        writer.WriteMapHeader(2);
        writer.WriteUInt(1); writer.WriteBytes(callId);
        writer.WriteUInt(2); writer.WriteInt((int)track);
        byte[] response = await SendCallRequestAsync("sfu/unpublish", writer.ToArray(), 1024, ct).ConfigureAwait(false);
        ParseAck(response);
    }

    public async Task<IReadOnlyList<CallIceServer>> GetCallIceServersAsync(byte[] callId, CancellationToken ct = default)
    {
        byte[] response = await SendCallRequestAsync("ice-servers", CallOnly(callId), 32_768, ct).ConfigureAwait(false);
        var reader = new CborCanonicalReader(response);
        int count = reader.ReadArrayHeader(8);
        var servers = new List<CallIceServer>(count);
        for (int i = 0; i < count; i++)
        {
            int fields = reader.ReadMapHeader(3);
            if (fields < 1) throw new InvalidDataException("Invalid ICE server entry.");
            byte[]? previousKey = null;
            ReadCallKey(ref reader, 1, ref previousKey);
            int urlCount = reader.ReadArrayHeader(16);
            var urls = new string[urlCount];
            for (int u = 0; u < urlCount; u++) urls[u] = reader.ReadText(256);
            string? username = null;
            string? credential = null;
            for (int f = 1; f < fields; f++)
            {
                ReadOnlySpan<byte> keyBytes = reader.ReadEncodedMapKeyAndAdvance(out long key);
                if (previousKey is not null && CborCanonicalWriter.CompareCanonicalBytes(previousKey, keyBytes) >= 0)
                    throw new InvalidDataException("ICE server fields must be canonical.");
                previousKey = keyBytes.ToArray();
                switch (key)
                {
                    case 2: username = reader.ReadText(256); break;
                    case 3: credential = reader.ReadText(256); break;
                    default: throw new InvalidDataException("Unknown ICE server field.");
                }
            }
            if (urls.Length > 0) servers.Add(new CallIceServer(urls, username, credential));
        }
        reader.EnsureConsumed();
        return servers;
    }

    public async Task RenegotiateCallAsync(byte[] callId, string sessionId, string answerSdp,
        CancellationToken ct = default)
    {
        ValidateShortText(sessionId, 128, nameof(sessionId));
        ValidateSdp(answerSdp, nameof(answerSdp));

        using var writer = new CborCanonicalWriter(16 + answerSdp.Length);
        writer.WriteMapHeader(3);
        writer.WriteUInt(1); writer.WriteBytes(callId);
        writer.WriteUInt(2); writer.WriteText(sessionId);
        writer.WriteUInt(3); writer.WriteText(answerSdp);
        byte[] response = await SendCallRequestAsync("sfu/renegotiate", writer.ToArray(), 1024, ct).ConfigureAwait(false);
        ParseAck(response);
    }

    private async Task<byte[]> SendCallRequestAsync(string action, byte[] body, int maxResponseBytes, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(activeSessionToken) || deviceProofKey is null)
            throw new InvalidOperationException("A linked device session is required.");
        using var request = BuildCborPost("/v1/calls/" + action, body, includeSession: true);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        await ThrowIfAuthFailureAsync(response, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Call service returned {(int)response.StatusCode}.", null, response.StatusCode);
        return await ReadBoundedBytesAsync(response.Content, maxResponseBytes, ct).ConfigureAwait(false);
    }

    private static byte[] CallOnly(byte[] callId)
    {
        if (callId.Length != 32) throw new ArgumentException("Call ID must be 32 bytes.", nameof(callId));
        using var writer = new CborCanonicalWriter(40);
        writer.WriteMapHeader(1);
        writer.WriteUInt(1); writer.WriteBytes(callId);
        return writer.ToArray();
    }

    private static CallSnapshot ParseCallSnapshot(byte[] response, byte[] expectedCallId, byte[]? expectedContext)
    {
        var reader = new CborCanonicalReader(response);
        if (reader.ReadMapHeader(4) != 4) throw new InvalidDataException("Invalid call snapshot.");
        byte[]? previousKey = null;
        ReadCallKey(ref reader, 1, ref previousKey); byte[] callId = reader.ReadBytes(32).ToArray();
        ReadCallKey(ref reader, 2, ref previousKey); byte[] context = reader.ReadBytes(32).ToArray();
        ReadCallKey(ref reader, 3, ref previousKey); CallPhase phase = ParseCallPhase(reader.ReadText(16));
        ReadCallKey(ref reader, 4, ref previousKey);
        int count = reader.ReadArrayHeader(32);
        var participants = new List<CallParticipant>(count);
        for (int i = 0; i < count; i++)
        {
            if (reader.ReadMapHeader(5) != 5) throw new InvalidDataException("Invalid call participant.");
            byte[]? participantKey = null;
            ReadCallKey(ref reader, 1, ref participantKey); byte[] account = reader.ReadBytes(32).ToArray();
            ReadCallKey(ref reader, 2, ref participantKey); byte[] device = reader.ReadBytes(16).ToArray();
            ReadCallKey(ref reader, 3, ref participantKey); string state = reader.ReadText(16);
            ReadCallKey(ref reader, 4, ref participantKey); string sfuSession = reader.ReadText(128);
            ReadCallKey(ref reader, 5, ref participantKey);
            int trackCount = reader.ReadArrayHeader(4);
            var tracks = new List<CallTrackInfo>(trackCount);
            for (int t = 0; t < trackCount; t++)
            {
                if (reader.ReadMapHeader(2) != 2) throw new InvalidDataException("Invalid call track.");
                byte[]? trackKey = null;
                ReadCallKey(ref reader, 1, ref trackKey); int kindValue = reader.ReadInt32();
                ReadCallKey(ref reader, 2, ref trackKey); string publishSession = reader.ReadText(128);
                if (kindValue is < 1 or > 3 || publishSession.Length is < 8 or > 128)
                    throw new InvalidDataException("Invalid call track binding.");
                CallTrackKind kind = (CallTrackKind)kindValue;
                if (tracks.Any(existing => existing.Kind == kind))
                    throw new InvalidDataException("Duplicate call track kind.");
                tracks.Add(new CallTrackInfo(kind, publishSession));
            }
            if (state != "joined" || sfuSession.Length > 128)
                throw new InvalidDataException("Invalid call participant state.");
            participants.Add(new CallParticipant(account, device, sfuSession, tracks));
        }
        reader.EnsureConsumed();
        if (!callId.AsSpan().SequenceEqual(expectedCallId) ||
            expectedContext is not null && !context.AsSpan().SequenceEqual(expectedContext))
            throw new InvalidDataException("Call snapshot does not match the requested call.");
        return new CallSnapshot(callId, context, phase, participants);
    }

    private static SfuCallDescription ParseSfuDescription(byte[] response, bool includeTrackName)
    {
        var reader = new CborCanonicalReader(response);
        int fields = includeTrackName ? 4 : 3;
        if (reader.ReadMapHeader(fields) != fields) throw new InvalidDataException("Invalid SFU call response.");
        byte[]? previousKey = null;
        ReadCallKey(ref reader, 1, ref previousKey); string type = reader.ReadText(16);
        ReadCallKey(ref reader, 2, ref previousKey); string sdp = reader.ReadText(65_536);
        ReadCallKey(ref reader, 3, ref previousKey); bool requiresRenegotiation = reader.ReadBool();
        string? trackName = null;
        if (includeTrackName)
        {
            ReadCallKey(ref reader, 4, ref previousKey); trackName = reader.ReadText(160);
            if (trackName.Length == 0) throw new InvalidDataException("SFU response is missing the track name.");
        }
        reader.EnsureConsumed();
        if (type is not ("offer" or "answer") || sdp.Length is < 32 or > 65_536)
            throw new InvalidDataException("Invalid SFU session description.");
        return new SfuCallDescription(type, sdp, requiresRenegotiation, trackName);
    }

    private static void ParseAck(byte[] response)
    {
        var reader = new CborCanonicalReader(response);
        if (reader.ReadMapHeader(1) != 1) throw new InvalidDataException("Invalid call acknowledgement.");
        byte[]? previousKey = null;
        ReadCallKey(ref reader, 1, ref previousKey);
        if (!reader.ReadBool()) throw new InvalidDataException("Call request was not accepted.");
        reader.EnsureConsumed();
    }

    private static CallPhase ParseCallPhase(string value) => value switch
    {
        "ringing" => CallPhase.Ringing,
        "active" => CallPhase.Active,
        "ended" => CallPhase.Ended,
        _ => throw new InvalidDataException("Unknown call state.")
    };

    private static void ReadCallKey(ref CborCanonicalReader reader, int expected, ref byte[]? previousKey)
    {
        ReadOnlySpan<byte> raw = reader.ReadEncodedMapKeyAndAdvance(out long actual);
        if (actual != expected) throw new InvalidDataException("Unexpected call response field.");
        if (previousKey is not null && CborCanonicalWriter.CompareCanonicalBytes(previousKey, raw) >= 0)
            throw new InvalidDataException("Call response keys are not canonical.");
        previousKey = raw.ToArray();
    }

    private static void ValidateCallTrack(CallTrackKind track)
    {
        if (track is not (CallTrackKind.Audio or CallTrackKind.Video or CallTrackKind.Screen))
            throw new ArgumentOutOfRangeException(nameof(track));
    }

    private static void ValidateShortText(string value, int maxLength, string name)
    {
        if (string.IsNullOrEmpty(value) || value.Length > maxLength || value.Any(char.IsControl))
            throw new ArgumentException("Call protocol text is invalid.", name);
    }

    private static void ValidateSdp(string sdp, string name)
    {
        if (sdp.Length is < 32 or > 65_536 || !sdp.StartsWith("v=0", StringComparison.Ordinal) ||
            (!sdp.Contains('\n') && !sdp.Contains('\r')))
            throw new ArgumentException("Session description is invalid.", name);
    }
}
