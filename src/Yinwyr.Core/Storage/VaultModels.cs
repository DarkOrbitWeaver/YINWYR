namespace Yinwyr.Core.Storage;

public enum ProfileVisibility
{
    Everyone = 0,
    ContactsOnly = 1,
    Nobody = 2
}

public sealed record LocalProfile(string? DisplayNameOverride, byte[]? AvatarImage, ProfileVisibility Visibility = ProfileVisibility.Everyone);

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
    long UpdatedAtUnixSeconds,
    bool IsNewPerson = false)
{
    // Someone who wrote out of the blue can't ring until they have been added.
    public static bool MayCall(FriendTrustState trust, bool isNewPerson) =>
        trust == FriendTrustState.Verified || trust == FriendTrustState.Pinned && !isNewPerson;
}

public sealed record StoredConversation(
    string ChatId,
    byte[] PeerAccountId,
    byte[] GroupId,
    bool IsPinned,
    bool IsMuted,
    bool IsArchived,
    long LastActivityUnixSeconds,
    ConversationKind Kind = ConversationKind.Direct);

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

public sealed record StoredPendingTextSend(
    string EventId,
    string ChatId,
    byte[] PeerAccountId,
    string Body,
    string? ReplyToId,
    long CreatedAtUnixSeconds,
    long LogicalSequence,
    MessageDeliveryState Delivery,
    string? Reason);

public sealed record StoredPendingAttachmentSend(
    string EventId,
    string ChatId,
    byte[] PeerAccountId,
    Guid AttachmentId,
    long CreatedAtUnixSeconds,
    long LogicalSequence,
    MessageDeliveryState Delivery,
    string? Reason);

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

public enum ReceiveGapKind
{
    MissingGenerations = 1,
    UnrecoverableSkippedKeys = 2,
    ForwardSkipExceeded = 3,
    SkippedKeyBudgetExhausted = 4,
    GenerationExhausted = 5,
    ExpiredPreviousEpoch = 6,
    UnavailableEpoch = 7,
    CorruptPreviousEpoch = 8,
    HandshakeGap = 9
}

public sealed record StoredReceiveGap(
    long GapId,
    byte[] GroupId,
    ulong Epoch,
    uint? SenderLeaf,
    ReceiveGapKind Kind,
    uint? FromGeneration,
    uint? ToGeneration,
    long MissingCount,
    bool RequiresRejoin,
    bool IsAuthenticated,
    bool IsResolved,
    long FirstSeenAtUnixSeconds,
    long LastSeenAtUnixSeconds);

public sealed record StoredUnsupportedEvent(
    byte[] DeliveryId,
    byte[] GroupId,
    string ChatId,
    ulong Epoch,
    byte[] SenderDeviceId,
    string? EventId,
    int? EventKind,
    string Reason,
    long ReceivedAtUnixSeconds);
