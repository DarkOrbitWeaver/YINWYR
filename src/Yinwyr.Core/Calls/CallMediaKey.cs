using System.Security.Cryptography;
using System.Text;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Media;
using Yinwyr.Core.Mls;

namespace Yinwyr.Core.Calls;

public enum CallTrackKind : byte
{
    Audio = 1,
    Video = 2,
    Screen = 3,
}

// One MLS epoch and call produce a distinct SFrame key for each sender track.
// A peer can derive the same key only while it is in the same group epoch.
public sealed class CallMediaKey : IDisposable
{
    private const string ExporterLabel = "yinwyr-call-media-v1";
    private const string ContextDomain = "yinwyr-call-media-context-v1";
    private const int KeyBytes = 32;
    private const SFrameCipherSuite FrameSuite = SFrameCipherSuite.Aes256GcmSha512;

    private SFrameSender? sender;
    private SFrameReceiver? receiver;
    private bool disposed;

    public byte[] CallId { get; }
    public byte[] GroupId { get; }
    public ulong Epoch { get; }
    public uint SenderLeafIndex { get; }
    public byte[] SenderDeviceId { get; }
    public CallTrackKind Track { get; }
    public ulong KeyId { get; }

    private CallMediaKey(MlsGroupSession session, ReadOnlySpan<byte> callId, uint senderLeafIndex,
        ReadOnlySpan<byte> senderDeviceId, CallTrackKind track, bool outbound)
    {
        ValidateTrack(track);
        if (callId.Length != 32) throw new ArgumentException("Call ID must be 32 bytes.", nameof(callId));
        if (senderDeviceId.Length != 16) throw new ArgumentException("Sender device ID must be 16 bytes.", nameof(senderDeviceId));

        CallId = callId.ToArray();
        GroupId = session.GroupContext.GroupId.ToArray();
        Epoch = session.GroupContext.Epoch;
        SenderLeafIndex = senderLeafIndex;
        SenderDeviceId = senderDeviceId.ToArray();
        Track = track;
        KeyId = DeriveKeyId(senderLeafIndex, track);

        byte[] baseKey = DeriveBaseKey(session, CallId, SenderLeafIndex, SenderDeviceId, track);
        try
        {
            if (outbound)
            {
                sender = new SFrameSender(FrameSuite, KeyId, baseKey);
            }
            else
            {
                receiver = new SFrameReceiver();
                receiver.AddKey(KeyId, FrameSuite, baseKey);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(baseKey);
        }
    }

    public static CallMediaKey CreateOutbound(MlsGroupSession session, ReadOnlySpan<byte> callId,
        ReadOnlySpan<byte> senderDeviceId, CallTrackKind track)
    {
        ArgumentNullException.ThrowIfNull(session);
        VerifyLeaf(session, session.OwnLeafIndex, senderDeviceId);
        return new CallMediaKey(session, callId, session.OwnLeafIndex, senderDeviceId, track, outbound: true);
    }

    public static CallMediaKey CreateInbound(MlsGroupSession session, ReadOnlySpan<byte> callId,
        uint senderLeafIndex, ReadOnlySpan<byte> senderDeviceId, CallTrackKind track)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (senderLeafIndex == session.OwnLeafIndex)
            throw new InvalidOperationException("Reflected media from this device is not accepted.");
        VerifyLeaf(session, senderLeafIndex, senderDeviceId);
        return new CallMediaKey(session, callId, senderLeafIndex, senderDeviceId, track, outbound: false);
    }

    public byte[] Protect(ReadOnlySpan<byte> plaintext)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (sender is null) throw new InvalidOperationException("This media key is receive-only.");
        if (plaintext.IsEmpty || plaintext.Length > 65_536)
            throw new ArgumentOutOfRangeException(nameof(plaintext));
        return sender.Encrypt(plaintext);
    }

    public byte[] Unprotect(ReadOnlySpan<byte> ciphertext)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (receiver is null) throw new InvalidOperationException("This media key is send-only.");
        return receiver.Decrypt(ciphertext);
    }

    internal static byte[] DeriveBaseKey(MlsGroupSession session, ReadOnlySpan<byte> callId,
        uint senderLeafIndex, ReadOnlySpan<byte> senderDeviceId, CallTrackKind track)
    {
        ValidateTrack(track);
        using var context = new TlsWriter(128);
        context.WriteVector(System.Text.Encoding.ASCII.GetBytes(ContextDomain));
        context.WriteVector(callId);
        context.WriteVector(session.GroupContext.GroupId);
        context.WriteUint64(session.GroupContext.Epoch);
        context.WriteUint32(senderLeafIndex);
        context.WriteVector(senderDeviceId);
        context.WriteUint8((byte)track);
        return session.ExportSecret(ExporterLabel, context.WrittenSpan, KeyBytes);
    }

    internal static ulong DeriveKeyId(uint senderLeafIndex, CallTrackKind track)
    {
        ValidateTrack(track);
        return ((ulong)senderLeafIndex << 8) | (byte)track;
    }

    private static void VerifyLeaf(MlsGroupSession session, uint leafIndex, ReadOnlySpan<byte> deviceId)
    {
        if (leafIndex >= (uint)session.Tree.LeafCount)
            throw new CryptographicException("Media sender leaf is outside the MLS tree.");
        MlsLeafNode leaf = session.Tree.GetLeaf((int)leafIndex)
            ?? throw new CryptographicException("Media sender leaf is blank.");
        if (!leaf.Credential.Identity.AsSpan().SequenceEqual(deviceId))
            throw new CryptographicException("Media sender device does not match the MLS leaf.");
    }

    private static void ValidateTrack(CallTrackKind track)
    {
        if (track is not (CallTrackKind.Audio or CallTrackKind.Video or CallTrackKind.Screen))
            throw new ArgumentOutOfRangeException(nameof(track));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        sender?.Dispose();
        sender = null;
        receiver?.Dispose();
        receiver = null;
    }
}

// One call media session owns one SFrame key per track and sender device for its
// full lifetime. Reusing the key across publisher/receiver replacement keeps the
// counter and replay window continuous; a new session must never recreate it.
public sealed class CallMediaKeyOwner : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<CallTrackKind, CallMediaKey> outbound = [];
    private readonly Dictionary<(string Device, CallTrackKind Kind), CallMediaKey> inbound = [];
    private bool disposed;

    public async Task<CallMediaKey> GetOutboundAsync(CallTrackKind kind,
        Func<CancellationToken, Task<CallMediaKey>> create, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(create);
        ObjectDisposedException.ThrowIf(disposed, this);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (outbound.TryGetValue(kind, out CallMediaKey? existing)) return existing;
            CallMediaKey created = await create(ct).ConfigureAwait(false);
            outbound[kind] = created;
            return created;
        }
        finally { gate.Release(); }
    }

    public async Task<CallMediaKey> GetInboundAsync(byte[] senderDeviceId, CallTrackKind kind,
        Func<CancellationToken, Task<CallMediaKey>> create, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(senderDeviceId);
        ArgumentNullException.ThrowIfNull(create);
        ObjectDisposedException.ThrowIf(disposed, this);
        string device = Convert.ToHexString(senderDeviceId);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var slot = (device, kind);
            if (inbound.TryGetValue(slot, out CallMediaKey? existing)) return existing;
            CallMediaKey created = await create(ct).ConfigureAwait(false);
            inbound[slot] = created;
            return created;
        }
        finally { gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            disposed = true;
            foreach (CallMediaKey key in outbound.Values) key.Dispose();
            foreach (CallMediaKey key in inbound.Values) key.Dispose();
            outbound.Clear();
            inbound.Clear();
        }
        finally { gate.Release(); }
    }
}
