using Yinwyr.Core.Messaging;

namespace Yinwyr.Core;

public enum AppRoute
{
    Messages,
    Friends,
    Settings
}

public enum ConversationKind
{
    Direct = 0,
    SavedMessages = 1,
    Group = 2
}

public sealed record GroupMemberEntry(
    string AccountId,
    string DisplayName,
    string Handle,
    bool IsAdmin,
    long AvatarRevision = 0);

public enum SettingsSection
{
    Account,
    Privacy,
    Devices,
    CloudSync,
    Notifications,
    Appearance,
    Storage,
    About
}

public enum MessageDeliveryState
{
    Draft,
    Queued,
    WaitingProof,
    Sending,
    Sent,
    Delivered,
    Failed,
    Uncertain,
    Cancelled,
    Expired,
    Synced,
    Saved
}

public enum FriendTrustState
{
    Verified,
    PendingVerification,
    IdentityChanged,
    Blocked,
    // Pinned from a witnessed first message: same root pin as Verified, but the
    // person is not a friend until Add friend says so.
    Pinned
}

public sealed record MessageCursor(long CreatedAt, long LogicalSequence, string EventId);

public sealed record MessageWindow(IReadOnlyList<MessageEntry> Messages, bool HasOlder, bool HasNewer);

public sealed record MessageSearchResults(IReadOnlyList<MessageCursor> Matches, bool Truncated);

public sealed record InboxSyncChat(string ChatId, int Count, bool IsMuted, string Preview = "");

public sealed record InboxSyncResult(bool Changed, IReadOnlyList<InboxSyncChat> Received, long? RetryAfterSeconds = null);

public sealed record MessageDetails(string Author, bool IsOwn, long CreatedAt, long? EditedAt, long? ExpiresAt,
    bool IsWithdrawn, MessageDeliveryState Delivery, bool CanSave, UploadState Upload = UploadState.None);

// The encrypted copy of a file this device sent, kept by the service for others to download.
public enum UploadState { None, Available, Deleted }

public enum SharedAttachmentFilter { All, Media, Files, Audio, Links }

public abstract record SharedItem(string EventId, long CreatedAt);
public sealed record SharedAttachmentEntry(string EventId, AttachmentInfo Info, long CreatedAt) : SharedItem(EventId, CreatedAt);
public sealed record SharedLinkEntry(string EventId, Uri Link, long CreatedAt) : SharedItem(EventId, CreatedAt);

public sealed record MessageEntry(
    string Id,
    string Author,
    string Body,
    string Timestamp,
    bool IsOwn,
    bool IsUnread,
    MessageDeliveryState Delivery,
    string DateGroup = "Today",
    string? ReplyAuthor = null,
    string? ReplyPreview = null,
    bool IsEdited = false,
    bool IsWithdrawn = false,
    IReadOnlyList<string>? Reactions = null,
    string? OwnReaction = null,
    AttachmentInfo? Attachment = null,
    MessageRevision? Revision = null,
    string? EditDraft = null,
    MessageRevision? EditDraftRevision = null,
    bool CanForward = false,
    bool CanSave = false,
    MessageCursor? Cursor = null,
    AttachmentAlbumItem? Album = null,
    bool IsPendingSend = false,
    string? DeliveryNote = null,
    string? SenderAccountId = null,
    long SenderAvatarRevision = 0);

public sealed record ConversationEntry(
    string Id,
    string DisplayName,
    string Handle,
    string Initial,
    string LastPreview,
    string LastTime,
    int UnreadCount,
    bool IsPinned,
    bool IsMuted,
    bool IsArchived,
    FriendTrustState Trust,
    string? StatusNote,
    IReadOnlyList<MessageEntry> Messages,
    string? PeerAccountId = null,
    string Draft = "",
    IReadOnlyList<AttachmentDraft>? AttachmentDrafts = null,
    string? ProfileName = null,
    bool HasOlderMessages = false,
    bool HasNewerMessages = false,
    ConversationKind Kind = ConversationKind.Direct,
    long DraftRevision = 0,
    bool IsNewPerson = false,
    bool AwaitsFirstContact = false,
    int MemberCount = 0,
    IReadOnlyList<GroupMemberEntry>? Members = null,
    long PeerAvatarRevision = 0)
{
    public string ContactId => PeerAccountId ?? Id;
    public bool CanCall => !IsGroup && Storage.StoredContact.MayCall(Trust, IsNewPerson);
    public bool IsSelfConversation => Kind == ConversationKind.SavedMessages;
    public bool IsGroup => Kind == ConversationKind.Group;
    public IReadOnlyList<AttachmentDraft> StagedFiles => AttachmentDrafts ?? [];
}

public sealed record FriendEntry(
    string Id,
    string DisplayName,
    string Handle,
    string Initial,
    FriendTrustState Trust,
    string VerificationFingerprint,
    string? AddedNote,
    bool HasExistingChat,
    string? LocalAlias = null,
    string? ProfileName = null,
    bool IsNewPerson = false,
    long AvatarRevision = 0);

public sealed record DeviceEntry(
    string Id,
    string Label,
    bool IsCurrentDevice,
    bool IsApprovingDevice,
    string AddedDate,
    string LastChecked,
    bool PendingRemoval = false,
    bool AwaitingOwnerAdmission = false);

public sealed record WorkspaceSnapshot(
    string AccountHandle,
    string AccountDisplayName,
    bool IsOnline,
    bool HasMissingProof,
    IReadOnlyList<ConversationEntry> Conversations,
    IReadOnlyList<FriendEntry> Friends,
    IReadOnlyList<DeviceEntry> Devices,
    string? AccountId = null,
    // Everyone blocked here, friend or not, so a block can always be lifted.
    IReadOnlyList<FriendEntry>? Blocked = null,
    bool SyncEnabled = false,
    long Revision = 0)
{
    public static WorkspaceSnapshot Empty { get; } = new(
        "",
        "",
        IsOnline: false,
        HasMissingProof: false,
        Conversations: [],
        Friends: [],
        Devices: []);
}
