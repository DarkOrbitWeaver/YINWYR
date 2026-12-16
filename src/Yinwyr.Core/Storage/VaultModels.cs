using Yinwyr.Core.Identity;

namespace Yinwyr.Core.Storage;

public sealed record StoredAccountState(
    byte[] AccountId,
    string Handle,
    string DisplayName,
    byte[] OwnDeviceId,
    bool IsApprovingDevice,
    byte[] ServiceP256PrivateKey,
    byte[] ServiceP256PublicKey,
    byte[] MlsSigningPrivateSeed,
    byte[] MlsSigningPublicKey,
    byte[] ArchiveWriterPrivateSeed,
    byte[] ArchiveWriterPublicKey,
    byte[]? WrappedAdminPrivateSeed,
    byte[] ControlChainHeadDigest,
    ulong HighWaterRecoveryGeneration,
    ulong HighWaterSequence,
    ulong HighWaterDeletionFloor,
    long HighWaterWitnessTimestamp,
    bool IsRetired,
    bool IsFrozenEquivocation);

public sealed record StoredContact(
    byte[] AccountId,
    byte[] RecoveryPublicKey,
    string Handle,
    string DisplayName,
    FriendTrustState Trust,
    byte[]? InboxWriteCapability,
    byte[]? InboxReadCapability,
    string VerificationFingerprint,
    string? AddedNote,
    long UpdatedAtUnixSeconds);

public sealed record StoredConversation(
    string ChatId,
    byte[] PeerAccountId,
    byte[] GroupId,
    bool IsPinned,
    bool IsMuted,
    bool IsArchived,
    long LastActivityUnixSeconds);

public sealed record StoredChatEvent(
    string EventId,
    string ChatId,
    byte[] AuthorAccountId,
    byte[] AuthorDeviceId,
    long LogicalSequence,
    string EventType,
    string BodyText,
    string? ReplyToEventId,
    MessageDeliveryState DeliveryState,
    long CreatedAtUnixSeconds,
    long? ExpiresAtUnixSeconds,
    bool IsUnread,
    bool IsDeletedLocal);

public sealed record StoredOutboxAttempt(
    string AttemptId,
    string EventId,
    byte[] GroupId,
    byte[] TargetDeviceId,
    byte[] DeliveryId,
    byte[] SealedBytes,
    byte[] PayloadDigest,
    int AttemptCount,
    long NextRetryUnixSeconds,
    string Status,
    long CreatedAtUnixSeconds,
    bool IsSibling = false);

public sealed record StoredSyncState(
    byte[] AccountId,
    bool Enabled,
    ulong CurrentGeneration,
    ulong DeletionFloor,
    ulong WriterSequence,
    byte[]? HeadDigest,
    byte[]? HistoryWrappingKey,
    long LastCheckpointUnixSeconds,
    long BytesUsed);

public sealed record StoredSyncStageChunk(
    string ObjectId,
    ulong Generation,
    int ChunkIndex,
    int TotalChunks,
    byte[] WrappedDataKey,
    byte[] Nonce,
    byte[] Ciphertext,
    byte[] Digest,
    bool Uploaded);
