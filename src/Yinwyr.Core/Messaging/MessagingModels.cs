using System.Security.Cryptography;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Messaging;

public enum ApplicationEventKind : int
{
    TextMessage = 1,
    EditMessage = 2,
    WithdrawMessage = 3,
    Reaction = 4,
    DeliveryReceipt = 5,
    CapabilityRotation = 6,
    HistoryKeyGrant = 7,
    TextAttachment = 8,
    FileAttachment = 9,
    TypingIndicator = 10,
    PresencePing = 11,
    ProfileUpdate = 12,
    GroupMeta = 13,
    GroupMessage = 14,
    GroupTypingIndicator = 15,
    ConversationPreference = 16,
    ConversationRead = 17
}

public readonly record struct MessageRevision(long Order, string MutationId);

// Authenticated payload carried inside MLS PrivateMessage application ciphertext.
public sealed record AuthenticatedAppEvent(
    string EventId,
    byte[] ConversationGroupId,
    byte[] AuthorAccountId,
    byte[] AuthorDeviceId,
    long LogicalSequence,
    ApplicationEventKind Kind,
    string BodyText,
    string? TargetEventId,
    long CreatedAtUnixSeconds,
    long? ExpiresAtUnixSeconds,
    byte[]? BinaryPayload)
{
    public const int MaxBodyUtf8Bytes = 8192;
    private const int MaxBinaryPayloadBytes = 32_768;

    private void Validate(bool allowUnknownKind)
    {
        if (ConversationGroupId.Length != 32 || AuthorAccountId.Length != 32 || AuthorDeviceId.Length != 16 ||
            string.IsNullOrWhiteSpace(EventId) || System.Text.Encoding.UTF8.GetByteCount(EventId) > 128 ||
            LogicalSequence < 0 || (int)Kind <= 0 || (!allowUnknownKind && !Enum.IsDefined(Kind)))
            throw new InvalidDataException("Invalid application event identity or type.");
        if (BinaryPayload is { Length: > MaxBinaryPayloadBytes } ||
            TargetEventId is not null && System.Text.Encoding.UTF8.GetByteCount(TargetEventId) > 128)
            throw new InvalidDataException("Oversized application event field.");
        if (CreatedAtUnixSeconds is < 0 or > 253402300799 ||
            (ExpiresAtUnixSeconds is long expiry && (expiry <= CreatedAtUnixSeconds || expiry > 253402300799)))
            throw new InvalidDataException("Invalid event time.");
        if (Kind == ApplicationEventKind.DeliveryReceipt &&
            (string.IsNullOrWhiteSpace(TargetEventId) || BodyText.Length != 0 || BinaryPayload is not null))
            throw new InvalidDataException("Invalid delivery receipt.");
        if (Kind == ApplicationEventKind.EditMessage &&
            (string.IsNullOrWhiteSpace(TargetEventId) || TargetEventId == EventId || LogicalSequence > 253402300799 ||
             string.IsNullOrWhiteSpace(BodyText) || BinaryPayload is not null))
            throw new InvalidDataException("Invalid message edit.");
        if (Kind == ApplicationEventKind.WithdrawMessage &&
            (string.IsNullOrWhiteSpace(TargetEventId) || TargetEventId == EventId || LogicalSequence > 253402300799 ||
             BodyText.Length != 0 || BinaryPayload is not null))
            throw new InvalidDataException("Invalid message withdrawal.");
        if (Kind == ApplicationEventKind.Reaction &&
            (string.IsNullOrWhiteSpace(TargetEventId) || TargetEventId == EventId || LogicalSequence > 253402300799 ||
             System.Text.Encoding.UTF8.GetByteCount(BodyText) > 64 || BinaryPayload is not null))
            throw new InvalidDataException("Invalid reaction.");
        if (Kind is ApplicationEventKind.TextAttachment or ApplicationEventKind.FileAttachment)
        {
            if (BodyText.Length != 0 || BinaryPayload is null)
                throw new InvalidDataException("Invalid attachment event.");
            var descriptor = AttachmentManifest.Describe(BinaryPayload, ConversationGroupId);
            if (Kind == ApplicationEventKind.TextAttachment && descriptor.Info.Kind != AttachmentKind.Text)
                throw new InvalidDataException("Invalid text attachment type.");
        }
        if (Kind == ApplicationEventKind.TypingIndicator &&
            (BodyText.Length != 0 || BinaryPayload is { Length: > 16 }))
            throw new InvalidDataException("Invalid typing indicator.");
        if (Kind == ApplicationEventKind.PresencePing &&
            (BodyText.Length != 0 || BinaryPayload is { Length: > 32 }))
            throw new InvalidDataException("Invalid presence ping.");
        if (Kind == ApplicationEventKind.ProfileUpdate &&
            (BodyText.Length != 0 || BinaryPayload is null or { Length: 0 }))
            throw new InvalidDataException("Invalid profile update.");
        if (Kind == ApplicationEventKind.GroupMeta &&
            (BodyText.Length != 0 || BinaryPayload is null or { Length: 0 }))
            throw new InvalidDataException("Invalid group metadata.");
        if (Kind == ApplicationEventKind.GroupMessage &&
            (BodyText.Length != 0 || BinaryPayload is null or { Length: 0 }))
            throw new InvalidDataException("Invalid group message.");
        if (Kind == ApplicationEventKind.GroupTypingIndicator &&
            (BodyText.Length != 0 || TargetEventId is not null || !GroupTypingSignal.TryDecode(BinaryPayload, out _) ||
             ExpiresAtUnixSeconds - CreatedAtUnixSeconds != GroupTypingSignal.LifetimeSeconds))
            throw new InvalidDataException("Invalid group typing indicator.");
    }

    public byte[] Encode()
    {
        Validate(allowUnknownKind: false);
        int bodyLen = System.Text.Encoding.UTF8.GetByteCount(BodyText);
        if (bodyLen > MaxBodyUtf8Bytes)
            throw new InvalidDataException($"Message text exceeds {MaxBodyUtf8Bytes} UTF-8 bytes.");

        int fieldCount = 8;
        if (TargetEventId is not null) fieldCount++;
        if (ExpiresAtUnixSeconds.HasValue) fieldCount++;
        if (BinaryPayload is not null) fieldCount++;
        // Fixed fields and CBOR headers fit in 512 bytes. Reserve once so a secret-bearing buffer never grows.
        using var w = new CborCanonicalWriter(512 + bodyLen + (BinaryPayload?.Length ?? 0));
        w.WriteMapHeader(fieldCount);
        w.WriteUInt(1);
        w.WriteText(EventId);
        w.WriteUInt(2);
        w.WriteBytes(ConversationGroupId);
        w.WriteUInt(3);
        w.WriteBytes(AuthorAccountId);
        w.WriteUInt(4);
        w.WriteBytes(AuthorDeviceId);
        w.WriteUInt(5);
        w.WriteInt(LogicalSequence);
        w.WriteUInt(6);
        w.WriteInt((int)Kind);
        w.WriteUInt(7);
        w.WriteText(BodyText);
        if (TargetEventId is not null)
        {
            w.WriteUInt(8);
            w.WriteText(TargetEventId);
        }
        w.WriteUInt(9);
        w.WriteInt(CreatedAtUnixSeconds);
        if (ExpiresAtUnixSeconds.HasValue)
        {
            w.WriteUInt(10);
            w.WriteInt(ExpiresAtUnixSeconds.Value);
        }
        if (BinaryPayload is not null)
        {
            w.WriteUInt(11);
            w.WriteBytes(BinaryPayload);
        }
        return w.ToArray();
    }

    public static AuthenticatedAppEvent Decode(ReadOnlySpan<byte> bytes) =>
        DecodeCore(bytes, allowUnknownKind: false);

    internal static AuthenticatedAppEvent DecodeForReceive(ReadOnlySpan<byte> bytes) =>
        DecodeCore(bytes, allowUnknownKind: true);

    private static AuthenticatedAppEvent DecodeCore(ReadOnlySpan<byte> bytes, bool allowUnknownKind)
    {
        var r = new CborCanonicalReader(bytes);
        int count = r.ReadMapHeader(16);

        string? eid = null, body = null, target = null;
        byte[]? gid = null, aid = null, did = null;
        ReadOnlySpan<byte> binary = default;
        bool hasBinary = false;
        long seq = 0, ts = 0, exp = 0;
        ApplicationEventKind kind = 0;
        bool sawSeq = false, sawKind = false, sawTs = false, sawExp = false;
        byte[]? prevKey = null;

        for (int i = 0; i < count; i++)
        {
            var kb = r.ReadEncodedMapKeyAndAdvance(out long key);
            if (prevKey is not null && CborCanonicalWriter.CompareCanonicalBytes(prevKey, kb) >= 0)
                throw new InvalidDataException("Non-canonical application event.");
            prevKey = kb.ToArray();

            switch (key)
            {
                case 1: eid = r.ReadText(128); break;
                case 2: gid = r.ReadBytes(64).ToArray(); break;
                case 3: aid = r.ReadBytes(32).ToArray(); break;
                case 4: did = r.ReadBytes(16).ToArray(); break;
                case 5: seq = r.ReadInt64(); sawSeq = true; break;
                case 6:
                {
                    long rawKind = r.ReadInt64();
                    if (rawKind is < 1 or > int.MaxValue)
                        throw new InvalidDataException("Invalid application event type.");
                    kind = (ApplicationEventKind)(int)rawKind;
                    sawKind = true;
                    break;
                }
                case 7: body = r.ReadText(MaxBodyUtf8Bytes); break;
                case 8: target = r.ReadText(128); break;
                case 9: ts = r.ReadInt64(); sawTs = true; break;
                case 10: exp = r.ReadInt64(); sawExp = true; break;
                case 11: binary = r.ReadBytes(MaxBinaryPayloadBytes); hasBinary = true; break;
                default: throw new InvalidDataException("Unknown field in application event.");
            }
        }
        r.EnsureConsumed();

        if (eid is null || gid is null || aid is null || did is null || body is null ||
            !sawSeq || !sawKind || !sawTs)
            throw new InvalidDataException("Incomplete application event.");

        byte[]? bin = hasBinary ? binary.ToArray() : null;
        try
        {
            var result = new AuthenticatedAppEvent(eid, gid, aid, did, seq, kind, body, target, ts, sawExp ? exp : null, bin);
            result.Validate(allowUnknownKind);
            return result;
        }
        catch
        {
            if (bin is not null) CryptographicOperations.ZeroMemory(bin);
            throw;
        }
    }
}

public sealed record RelayEnvelope(
    byte[] DeliveryId,
    long Sequence,
    byte[] Ciphertext,
    byte[] Digest,
    long ExpiresAtUnixSeconds);

public sealed record RelayPutResult(bool Accepted, bool IsConflict, bool IsBusy, long? RetryAfterSeconds,
    bool IsPermanentFailure = false, string? FailureCode = null);

public interface IRelayTransport
{
    Task<RelayPutResult> PutInboxAsync(
        byte[] destinationDeviceId,
        byte[] writeCapability,
        byte[] deliveryId,
        byte[] ciphertext,
        byte[] digest,
        long expiresAtUnixSeconds,
        CancellationToken ct = default);

    Task<RelayPutResult> PutSiblingInboxAsync(byte[] destinationDeviceId,byte[] writeCapability,byte[] deliveryId,
        byte[] ciphertext,byte[] digest,long expiresAtUnixSeconds,CancellationToken ct=default);

    Task<IReadOnlyList<RelayEnvelope>> PullInboxAsync(
        byte[] deviceId,
        long afterSequence,
        int limit,
        CancellationToken ct = default);

    Task AckInboxAsync(
        byte[] deviceId,
        IReadOnlyList<byte[]> deliveryIds,
        CancellationToken ct = default);
}

public sealed record PeerMessagingContext(
    string ChatId,
    byte[] GroupId,
    Identity.ControlChainState PeerChain,
    Identity.FreshnessDecision PeerProof);

public sealed record InboxDrainResult(
    int ProcessedCount,
    int QuarantinedCount,
    long HighestAckedSequence,
    bool ExhaustedScanBudget = false,
    int DeferredCount = 0,
    int GapCount = 0,
    int UnsupportedCount = 0);
