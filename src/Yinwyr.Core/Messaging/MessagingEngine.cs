using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Mls;
using Yinwyr.Core.Storage;

namespace Yinwyr.Core.Messaging;

public sealed record SendOutcome(string EventId, MessageDeliveryState State, string? ErrorMessage = null);

internal sealed record DirectSendAuthority(ControlChainState OwnChain, ControlChainState PeerChain,
    FreshnessDecision OwnProof, FreshnessDecision PeerProof);

public sealed class MessagingEngine
{
    private sealed record ForwardSource(string ChatId, string EventId);
    internal sealed record ForwardAttachmentSource(string ChatId, string EventId, byte[] ManifestDigest);
    public const int HealingEventCadence = 100;
    public const long HealingTimeCadenceSeconds = 24 * 3600;
    public const long DormantLeafLimitSeconds = 7 * 24 * 3600;
    public const long EnvelopeTtlSeconds = 7 * 24 * 3600;
    public const int PullBatchLimit = 32;
    public const int MaxPagesPerDrain = 16;
    // The relay permits 1,024 items and 8 MiB per mailbox. Allow for both 32-item
    // and 512 KiB page limits before an ordered transition, including an empty final page.
    private const int MaxPagesBeforeAdvance = 64;
    public const int MaxEnvelopeCiphertextBytes = 65_536;

    // The app shows these as they are, so they say what the person can do.
    internal const string ReconnectNeeded = "Messages in this chat stopped. Open Your devices in this chat and choose Reconnect chat.";
    private const string ProofsNeeded = "Couldn't check this contact with the service yet. Try again in a moment.";
    // A recovered account keeps the person and replaces their devices, so the code has to be
    // compared again before anything is sealed to the new devices. The note names that cause and
    // the one action that clears it, because the person cannot otherwise tell what happened.
    public const string IdentityChangedNote =
        "They recovered their account, so nothing sends until you compare the safety codes.";
    // The stored pin no longer matches the directory at all. Only an out of band comparison fixes this.
    public const string IdentityMismatchNote =
        "Their safety code no longer matches the one saved here. Compare the codes to reconnect.";
    private const string UnknownDevice = "This chat holds a device that isn't yours or theirs, so sending is stopped.";

    // Why nothing may be sent to this contact, or null when it may.
    internal static string? DescribeTrustRefusal(FriendTrustState? trust) => trust switch
    {
        FriendTrustState.Verified or FriendTrustState.Pinned => null,
        FriendTrustState.Blocked => "You blocked this contact.",
        FriendTrustState.IdentityChanged => IdentityChangedNote,
        null => "This person isn't in your contacts.",
        _ => "Compare safety codes before sending."
    };

    internal enum GroupRosterStatus
    {
        Exact = 0,
        // A device still has to be added or taken out. Nothing may be sealed until then.
        Changing = 1,
        UnauthorizedOrInvalid = 2
    }

    private readonly EncryptedVault vault;
    private readonly IRelayTransport transport;
    private SemaphoreSlim writerGate => vault.MessagingGate;

    public Action<string, string, bool>? OnTypingReceived { get; set; }
    public Action<string, string, long>? OnGroupTypingReceived { get; set; }
    public Action<string>? OnPresencePingReceived { get; set; }
    public Action<string, long>? OnProfileUpdated { get; set; }
    public Action<string>? OnGroupMetaUpdated { get; set; }

    public MessagingEngine(EncryptedVault vault, IRelayTransport transport)
    {
        this.vault = vault;
        this.transport = transport;
    }

    public async Task<SendOutcome> EnqueueAndSendTextAsync(
        string chatId,
        byte[] groupId,
        byte[] peerAccountId,
        ControlChainState ownChain,
        ControlChainState peerChain,
        FreshnessDecision ownProof,
        FreshnessDecision peerProof,
        string bodyText,
        string? replyToEventId,
        long nowUnixSeconds,
        CancellationToken ct = default,
        bool queueOnly = false,
        string? existingEventId = null,
        long? eventCreatedAtUnixSeconds = null,
        long? eventLogicalSequence = null,
        long draftRevision = 0)
    {
        bodyText = MessageText.Normalize(bodyText);
        if (string.IsNullOrWhiteSpace(bodyText))
            throw new ArgumentException("Message cannot be empty.", nameof(bodyText));

        return await EnqueueAppEventAsync(
            chatId, groupId, peerAccountId, ownChain, peerChain, ownProof, peerProof,
            ApplicationEventKind.TextMessage, bodyText, replyToEventId, nowUnixSeconds, ct, queueOnly,
            existingEventId: existingEventId,
            eventCreatedAtUnixSeconds: eventCreatedAtUnixSeconds,
            eventLogicalSequence: eventLogicalSequence, draftRevision: draftRevision).ConfigureAwait(false);
    }

    internal Task<SendOutcome> EnqueueForwardedTextAsync(string chatId, byte[] groupId, byte[] peerAccountId,
        ControlChainState ownChain, ControlChainState peerChain, FreshnessDecision ownProof, FreshnessDecision peerProof,
        string sourceChatId, string sourceEventId, string body, long nowUnixSeconds, CancellationToken ct = default, bool queueOnly = false)
    {
        body = MessageText.Normalize(body);
        if (string.IsNullOrWhiteSpace(body) || string.IsNullOrWhiteSpace(sourceChatId) || string.IsNullOrWhiteSpace(sourceEventId))
            throw new ArgumentException("A source message and its reviewed text are required.");
        return EnqueueAppEventAsync(chatId, groupId, peerAccountId, ownChain, peerChain, ownProof, peerProof,
            ApplicationEventKind.TextMessage, body, null, nowUnixSeconds, ct, queueOnly,
            forwardSource: new ForwardSource(sourceChatId, sourceEventId));
    }

    public Task<SendOutcome> EnqueueAndSendEditAsync(
        string chatId,
        byte[] groupId,
        byte[] peerAccountId,
        ControlChainState ownChain,
        ControlChainState peerChain,
        FreshnessDecision ownProof,
        FreshnessDecision peerProof,
        string targetEventId,
        string newBodyText,
        long nowUnixSeconds,
        CancellationToken ct = default,
        bool queueOnly = false,
        MessageRevision? expectedRevision = null)
    {
        newBodyText = MessageText.Normalize(newBodyText);
        if (string.IsNullOrWhiteSpace(targetEventId) || string.IsNullOrWhiteSpace(newBodyText))
            throw new ArgumentException("Target event and body are required.");

        return EnqueueAppEventAsync(
            chatId, groupId, peerAccountId, ownChain, peerChain, ownProof, peerProof,
            ApplicationEventKind.EditMessage, newBodyText, targetEventId, nowUnixSeconds, ct, queueOnly,
            expectedRevision: expectedRevision);
    }

    public Task<SendOutcome> EnqueueAndSendWithdrawAsync(
        string chatId,
        byte[] groupId,
        byte[] peerAccountId,
        ControlChainState ownChain,
        ControlChainState peerChain,
        FreshnessDecision ownProof,
        FreshnessDecision peerProof,
        string targetEventId,
        long nowUnixSeconds,
        CancellationToken ct = default,
        bool queueOnly = false)
    {
        if (string.IsNullOrWhiteSpace(targetEventId))
            throw new ArgumentException("Target event is required.");

        return EnqueueAppEventAsync(
            chatId, groupId, peerAccountId, ownChain, peerChain, ownProof, peerProof,
            ApplicationEventKind.WithdrawMessage, "", targetEventId, nowUnixSeconds, ct, queueOnly);
    }

    public Task<SendOutcome> EnqueueAndSendReactionAsync(
        string chatId,
        byte[] groupId,
        byte[] peerAccountId,
        ControlChainState ownChain,
        ControlChainState peerChain,
        FreshnessDecision ownProof,
        FreshnessDecision peerProof,
        string targetEventId,
        string reactionText,
        long nowUnixSeconds,
        CancellationToken ct = default,
        bool queueOnly = false)
    {
        if (string.IsNullOrWhiteSpace(targetEventId))
            throw new ArgumentException("Target event is required.");

        return EnqueueAppEventAsync(
            chatId, groupId, peerAccountId, ownChain, peerChain, ownProof, peerProof,
            ApplicationEventKind.Reaction, reactionText, targetEventId, nowUnixSeconds, ct, queueOnly);
    }

    internal Task<SendOutcome> SendStagedTextAttachmentAsync(string chatId, byte[] groupId,
        byte[] peerAccountId, Guid stagedId, string originalDraft,
        Func<CancellationToken, Task<DirectSendAuthority>> refreshAuthority,
        CancellationToken ct = default, bool queueOnly = false, long draftRevision = 0) =>
        SendStagedAttachmentAsync(chatId, groupId, peerAccountId, stagedId, originalDraft, refreshAuthority, ct, queueOnly,
            progress: null, forwardSource: null, existingEventId: null, eventCreatedAtUnixSeconds: null,
            eventLogicalSequence: null, draftRevision: draftRevision);

    internal async Task<SendOutcome> SendStagedAttachmentAsync(string chatId, byte[] groupId,
        byte[] peerAccountId, Guid stagedId, string? originalDraft,
        Func<CancellationToken, Task<DirectSendAuthority>> refreshAuthority,
        CancellationToken ct = default, bool queueOnly = false, IProgress<AttachmentProgress>? progress = null,
        ForwardAttachmentSource? forwardSource = null, string? existingEventId = null,
        long? eventCreatedAtUnixSeconds = null, long? eventLogicalSequence = null, long draftRevision = 0)
    {
        if (transport is not IEncryptedAttachmentTransport media)
            throw new InvalidOperationException("Encrypted attachment transfer is unavailable.");

        using var staged = vault.ReadStagedAttachmentForTransfer(groupId, stagedId, ct);
        var descriptor = AttachmentManifest.Describe(staged.Manifest, groupId);
        if (originalDraft is not null)
        {
            if (descriptor.Info.Kind != AttachmentKind.Text)
                throw new InvalidOperationException("The staged attachment is not text.");
            byte[] plaintext = AttachmentManifest.Open(staged.Manifest, groupId, staged.Ciphertext, ct);
            byte[]? draftBytes = null;
            try
            {
                if (originalDraft.Length > AttachmentManifest.MaxBytes)
                    throw new ArgumentException("The draft exceeds the attachment limit.", nameof(originalDraft));
                draftBytes = new UTF8Encoding(false, true).GetBytes(originalDraft);
                if (!CryptographicOperations.FixedTimeEquals(plaintext, draftBytes))
                    throw new InvalidOperationException("The draft changed before the attachment was sent.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
                if (draftBytes is not null) CryptographicOperations.ZeroMemory(draftBytes);
            }
        }

        var initial = await refreshAuthority(ct).ConfigureAwait(false);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account not initialized.");
        try
        {
            var contact = vault.FindContact(peerAccountId);
            if (account.IsRetired || account.IsFrozenEquivocation || contact?.Trust is not (FriendTrustState.Verified or FriendTrustState.Pinned) ||
                !contact.RecoveryPublicKey.AsSpan().SequenceEqual(initial.PeerChain.RootIdentityMaterial) ||
                !MatchesDirectChat(account, initial.OwnChain, initial.PeerChain, peerAccountId, groupId) ||
                !initial.OwnProof.IsCurrentFor(initial.OwnChain, now) || !initial.PeerProof.IsCurrentFor(initial.PeerChain, now) ||
                initial.OwnProof.WitnessTimestamp < account.HighWaterWitnessTimestamp ||
                !MatchesDurablePeerAuthority(vault, initial.PeerChain, initial.PeerProof))
                return new SendOutcome("", MessageDeliveryState.WaitingProof, ProofsNeeded);
        }
        finally { ClearAccountSecrets(account); }

        await AttachmentTransfer.UploadAsync(media, descriptor, staged.Ciphertext, ct, progress).ConfigureAwait(false);

        // Upload can take time. Obtain new proofs after the read-back and let the
        // same transactional send guard check them again before sealing the event.
        var authority = await refreshAuthority(ct).ConfigureAwait(false);
        now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return await EnqueueAppEventAsync(chatId, groupId, peerAccountId,
            authority.OwnChain, authority.PeerChain, authority.OwnProof, authority.PeerProof,
            originalDraft is null ? ApplicationEventKind.FileAttachment : ApplicationEventKind.TextAttachment,
            "", null, now, ct, queueOnly,
            staged.Manifest, stagedId, originalDraft, forwardAttachmentSource: forwardSource,
            existingEventId: existingEventId, eventCreatedAtUnixSeconds: eventCreatedAtUnixSeconds,
            eventLogicalSequence: eventLogicalSequence, draftRevision: draftRevision).ConfigureAwait(false);
    }

    internal async Task<SendOutcome> ForwardAttachmentAsync(string chatId, byte[] groupId, byte[] peerAccountId,
        string sourceChatId, byte[] sourceGroup, string sourceEventId, AttachmentInfo reviewedInfo,
        Func<CancellationToken, Task<DirectSendAuthority>> refreshAuthority, CancellationToken ct = default, bool queueOnly = false,
        IProgress<AttachmentProgress>? progress = null)
    {
        if (chatId == sourceChatId) throw new InvalidOperationException("Choose another conversation.");
        long cacheEpoch = vault.ReadDownloadCacheEpoch();
        using var stored = vault.ReadMessageAttachment(sourceChatId, sourceEventId, sourceGroup, forForward: true);
        var info = AttachmentManifest.Describe(stored.Manifest, sourceGroup).Info;
        if (info != reviewedInfo) throw new InvalidOperationException("The source attachment changed.");
        byte[] digest = SHA384.HashData(stored.Manifest);
        byte[]? plaintext = null;
        Guid? stagedId = null;
        try
        {
            byte[] opened = await OpenStoredAttachmentAsync(sourceChatId, sourceEventId, sourceGroup, stored, cacheEpoch, ct).ConfigureAwait(false);
            plaintext = opened;
            stagedId = await Task.Run(() => vault.StageForwardedAttachment(groupId, opened, info, ct), ct).ConfigureAwait(false);
            CryptographicOperations.ZeroMemory(plaintext);
            plaintext = null;
            return await SendStagedAttachmentAsync(chatId, groupId, peerAccountId, stagedId.Value, null,
                refreshAuthority, ct, queueOnly, progress, new(sourceChatId, sourceEventId, digest)).ConfigureAwait(false);
        }
        finally
        {
            if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
            if (stagedId is { } id) vault.DiscardStagedAttachment(groupId, id);
        }
    }

    internal async Task<byte[]> OpenAttachmentAsync(string chatId, string eventId, byte[] groupId,
        CancellationToken ct = default, IProgress<AttachmentProgress>? progress = null)
    {
        long cacheEpoch = vault.ReadDownloadCacheEpoch();
        using var stored = vault.ReadMessageAttachment(chatId, eventId, groupId);
        return await OpenStoredAttachmentAsync(chatId, eventId, groupId, stored, cacheEpoch, ct, progress).ConfigureAwait(false);
    }

    private async Task<byte[]> OpenStoredAttachmentAsync(string chatId, string eventId, byte[] groupId,
        StagedAttachment stored, long cacheEpoch, CancellationToken ct, IProgress<AttachmentProgress>? progress = null)
    {
        var descriptor = AttachmentManifest.Describe(stored.Manifest, groupId);
        if (stored.Ciphertext.Count != 0)
            return AttachmentManifest.Open(stored.Manifest, groupId, stored.Ciphertext, ct);
        if (transport is not IEncryptedAttachmentTransport media)
            throw new InvalidOperationException("Encrypted attachment transfer is unavailable.");

        var chunks = await AttachmentTransfer.DownloadAsync(media, descriptor, ct, progress).ConfigureAwait(false);
        byte[] plaintext = AttachmentManifest.Open(stored.Manifest, groupId, chunks, ct);
        try
        {
            vault.CacheMessageAttachment(chatId, eventId, groupId, stored.Manifest, chunks, cacheEpoch);
            return plaintext;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw;
        }
    }

    private async Task<SendOutcome> EnqueueAppEventAsync(
        string chatId,
        byte[] groupId,
        byte[] peerAccountId,
        ControlChainState ownChain,
        ControlChainState peerChain,
        FreshnessDecision ownProof,
        FreshnessDecision peerProof,
        ApplicationEventKind kind,
        string bodyText,
        string? targetEventId,
        long nowUnixSeconds,
        CancellationToken ct,
        bool queueOnly,
        byte[]? attachmentManifest = null,
        Guid? stagedId = null,
        string? matchingDraft = null,
        MessageRevision? expectedRevision = null,
        ForwardSource? forwardSource = null,
        ForwardAttachmentSource? forwardAttachmentSource = null,
        string? existingEventId = null,
        long? eventCreatedAtUnixSeconds = null,
        long? eventLogicalSequence = null,
        long draftRevision = 0)
    {
        List<StoredOutboxAttempt> attempts;
        string eventId;
        bool targetIsPending = false;

        await writerGate.WaitAsync(ct).ConfigureAwait(false);
        StoredAccountState? account = null;
        try
        {
            account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account not initialized.");
            if (account.IsRetired || account.IsFrozenEquivocation || ownChain.IsRetired || ownChain.IsFrozenEquivocation)
                return new SendOutcome("", MessageDeliveryState.Failed, "This account can't send from this device.");

            var contact = vault.FindContact(peerAccountId);
            if (DescribeTrustRefusal(contact?.Trust) is { } refusal)
                return new SendOutcome("", contact is null || contact.Trust == FriendTrustState.Blocked
                    ? MessageDeliveryState.Failed : MessageDeliveryState.WaitingProof, refusal);
            if (!contact!.RecoveryPublicKey.AsSpan().SequenceEqual(peerChain.RootIdentityMaterial))
                return new SendOutcome("", MessageDeliveryState.Failed, IdentityMismatchNote);
            foreach (var device in peerChain.ActiveDevices)
            {
                byte[]? cap = vault.ReadPeerMailboxCapability(peerAccountId, device.DeviceId, peerChain.RecoveryGeneration);
                if (cap is null)
                    return new SendOutcome("", MessageDeliveryState.WaitingProof, "One of their devices isn't ready for messages yet. Try again later.");
                CryptographicOperations.ZeroMemory(cap);
            }

            if (!MatchesDirectChat(account, ownChain, peerChain, peerAccountId, groupId) ||
                !ownProof.IsCurrentFor(ownChain, nowUnixSeconds) || !peerProof.IsCurrentFor(peerChain, nowUnixSeconds) ||
                ownProof.WitnessTimestamp < account.HighWaterWitnessTimestamp ||
                !MatchesDurablePeerAuthority(vault, peerChain, peerProof))
                return new SendOutcome("", MessageDeliveryState.WaitingProof, ProofsNeeded);

            if (kind == ApplicationEventKind.TextMessage && targetEventId is not null &&
                !vault.IsReplyTargetAvailable(chatId, targetEventId))
                return new SendOutcome("", MessageDeliveryState.Failed, EncryptedVault.ReplyTargetUnavailableMessage);

            vault.PurgeExpiredPreviousReceiveStates(
                Math.Max(nowUnixSeconds, Math.Max(ownProof.WitnessTimestamp, peerProof.WitnessTimestamp)),
                nowUnixSeconds);

            using var loaded = vault.LoadMlsGroupSessionWithDigest(groupId);
            if (loaded is null)
                return new SendOutcome("", MessageDeliveryState.Failed, "This chat isn't set up on this device.");
            var session = loaded.Session;

            if (!MatchesOwnLeaf(session, account))
                return new SendOutcome("", MessageDeliveryState.Failed, "This chat doesn't belong to this device.");
            if (vault.HasPendingGroupAdvance(groupId))
                return new SendOutcome("", MessageDeliveryState.WaitingProof, "This chat is updating its devices. Try again in a moment.");
            if (vault.HasBlockingHandshakeGap(groupId, session.GroupContext.Epoch))
                return new SendOutcome("", MessageDeliveryState.WaitingProof, ReconnectNeeded);
            if (!ValidateGroupMembershipAgainstRosters(session, ownChain, peerChain, out string? rosterError))
                return new SendOutcome("", MessageDeliveryState.WaitingProof, rosterError);
            if (session.IsOwnApplicationSenderExhausted)
            {
                vault.RecordReceiveGap(groupId, session.GroupContext.Epoch, session.OwnLeafIndex,
                    ReceiveGapKind.GenerationExhausted, uint.MaxValue, uint.MaxValue, 0,
                    requiresRejoin: true, isAuthenticated: true, nowUnixSeconds);
                return new SendOutcome("", MessageDeliveryState.WaitingProof, ReconnectNeeded);
            }

            eventId = existingEventId ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            if (eventId.Length != 32 || !eventId.All(Uri.IsHexDigit))
                throw new ArgumentException("Invalid pending event ID.", nameof(existingEventId));
            long eventCreatedAt = eventCreatedAtUnixSeconds ?? nowUnixSeconds;
            long logicalSeq = eventLogicalSequence ?? nowUnixSeconds;
            MessageRevision? editRevision = null;
            if (kind == ApplicationEventKind.EditMessage && targetEventId is not null)
            {
                editRevision = vault.ReadEditRevision(chatId, targetEventId, account.AccountId);
                if (editRevision is not { } prior || prior.Order >= 253402300799 ||
                    expectedRevision.HasValue && expectedRevision.Value != prior)
                    return new SendOutcome("", MessageDeliveryState.Failed, "This message can't be edited.");
                logicalSeq = Math.Max(nowUnixSeconds, prior.Order + 1);
            }
            if (kind == ApplicationEventKind.Reaction && targetEventId is not null)
            {
                long? priorOrder = vault.ReadReactionOrder(chatId, targetEventId, account.AccountId);
                if (!priorOrder.HasValue)
                {
                    // The target may still be an unsealed pending send with no event
                    // row. The reaction queues behind it instead of being dropped.
                    long? pendingOrder = vault.TryReadPendingReactionOrder(chatId, targetEventId, account.AccountId);
                    if (pendingOrder.HasValue)
                    {
                        priorOrder = pendingOrder;
                        targetIsPending = true;
                    }
                }
                if (!priorOrder.HasValue || priorOrder.Value >= 253402300799)
                    return new SendOutcome("", MessageDeliveryState.Failed, "This message is no longer available.");
                logicalSeq = Math.Max(nowUnixSeconds, checked(priorOrder.Value + 1));
            }

            var appEvent = new AuthenticatedAppEvent(
                eventId,
                groupId,
                account.AccountId,
                account.OwnDeviceId,
                logicalSeq,
                kind,
                bodyText,
                targetEventId,
                eventCreatedAt,
                ExpiresAtUnixSeconds: null,
                BinaryPayload: attachmentManifest);

            byte[] encodedEvent = appEvent.Encode();
            byte[] sealedBytes;
            try { sealedBytes = session.SealBucketedApplicationMessage(encodedEvent); }
            finally { CryptographicOperations.ZeroMemory(encodedEvent); }
            byte[] payloadDigest = SHA384.HashData(sealedBytes);

            attempts = AddressToEveryDevice(ownChain, peerChain, account.OwnDeviceId, eventId, groupId, sealedBytes, payloadDigest, nowUnixSeconds);

            if (attempts.Count == 0)
                return new SendOutcome("", MessageDeliveryState.WaitingProof, "This contact has no device that can receive messages.");

            var conversation = new StoredConversation(chatId, peerAccountId, groupId, false, false, false, nowUnixSeconds);
            var authority = new DirectAuthorityGuard(
                account.AccountId, ownChain.HeadDigest, peerChain.AccountId, peerChain.HeadDigest,
                peerChain.RootIdentityMaterial, ownProof.WitnessTimestamp, peerProof.WitnessTimestamp);
            if (kind is ApplicationEventKind.TextMessage or ApplicationEventKind.TextAttachment or ApplicationEventKind.FileAttachment)
            {
                bool isAttachment = kind != ApplicationEventKind.TextMessage;
                if (isAttachment && (attachmentManifest is null || stagedId is null ||
                    kind == ApplicationEventKind.TextAttachment && matchingDraft is null))
                    throw new InvalidOperationException("A verified staged attachment is required.");
                string label = kind == ApplicationEventKind.FileAttachment
                    ? AttachmentManifest.Describe(attachmentManifest!, groupId).Info.Name
                    : isAttachment ? "Text file" : bodyText;
                var storedEvent = new StoredChatEvent(
                    eventId,
                    chatId,
                    account.AccountId,
                    account.OwnDeviceId,
                    logicalSeq,
                    isAttachment ? "attachment" : "text",
                    label,
                    targetEventId,
                    MessageDeliveryState.Queued,
                    eventCreatedAt,
                    ExpiresAtUnixSeconds: null,
                    IsUnread: false,
                    IsDeletedLocal: false);
                if (isAttachment)
                {
                    vault.CommitSealedSend(conversation, storedEvent, attempts, session, nowUnixSeconds, authority,
                        loaded.Token, clearMatchingDraft: false, localMutation: (conn, tx) =>
                        {
                            if (forwardAttachmentSource is { } source)
                                EncryptedVault.RequireForwardAttachmentInTx(conn, tx, source.ChatId, source.EventId, source.ManifestDigest);
                            vault.PromoteStagedAttachmentInTx(conn, tx, eventId, chatId, groupId,
                                stagedId!.Value, attachmentManifest!, matchingDraft, draftRevision);
                        });
                }
                else
                {
                    try
                    {
                        vault.CommitSealedSend(conversation, storedEvent, attempts, session, nowUnixSeconds, authority, loaded.Token,
                            clearMatchingDraft: forwardSource is null, localMutation: forwardSource is null ? null : (conn, tx) =>
                                EncryptedVault.RequireForwardSourceInTx(conn, tx, forwardSource.ChatId, forwardSource.EventId, bodyText),
                            draftRevision: draftRevision);
                    }
                    catch (InvalidOperationException ex) when (ex.Message == EncryptedVault.ReplyTargetUnavailableMessage)
                    {
                        return new SendOutcome("", MessageDeliveryState.Failed, ex.Message);
                    }
                }
            }
            else
            {
                var hiddenControl = new StoredChatEvent(
                    eventId, chatId, account.AccountId, account.OwnDeviceId, logicalSeq,
                    "control", "", targetEventId, MessageDeliveryState.Queued, nowUnixSeconds, null, false, false);
                vault.CommitControlOutbox(conversation, hiddenControl, attempts, session, nowUnixSeconds, authority, loaded.Token, (conn, tx) =>
                {
                    if (kind == ApplicationEventKind.EditMessage && targetEventId is not null &&
                        EncryptedVault.ReadEditRevisionInTx(conn, tx, chatId, targetEventId, account.AccountId) != editRevision)
                        throw new InvalidOperationException("The message changed before the edit was saved.");
                    if (targetIsPending && targetEventId is not null &&
                        !EncryptedVault.PendingSendExistsInTx(conn, tx, chatId, targetEventId) &&
                        !EncryptedVault.ReplyTargetExistsInTx(conn, tx, chatId, targetEventId))
                        throw new InvalidOperationException("This message or change is no longer available.");
                    if (kind is ApplicationEventKind.EditMessage or ApplicationEventKind.WithdrawMessage or ApplicationEventKind.Reaction &&
                        targetEventId is not null && !EncryptedVault.ApplyMessageControlInTx(conn, tx, chatId, targetEventId,
                            account.AccountId, kind, bodyText, logicalSeq, eventId, nowUnixSeconds, deferMissing: targetIsPending))
                        throw new InvalidOperationException("This message or change is no longer available.");
                    if (kind == ApplicationEventKind.EditMessage && targetEventId is not null && editRevision is { } revision)
                        EncryptedVault.ClearMatchingEditDraftInTx(conn, tx, chatId, targetEventId, bodyText, revision);
                });
            }

        }
        finally
        {
            ClearAccountSecrets(account);
            writerGate.Release();
        }

        // A reaction queued behind a pending target stays sealed in the outbox
        // until the retry pass, after the target itself has been dispatched.
        if (queueOnly || targetIsPending) return new SendOutcome(eventId, MessageDeliveryState.Queued);
        var finalState = await DispatchOutboxAttemptsAsync(attempts, ownChain, peerChain, ownProof, peerProof, nowUnixSeconds, ct).ConfigureAwait(false);
        return new SendOutcome(eventId, finalState);
    }

    public async Task<bool> CancelQueuedAsync(string chatId, string eventId, CancellationToken ct = default)
    {
        await writerGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return vault.CancelBeforeRelease(chatId, eventId);
        }
        finally
        {
            writerGate.Release();
        }
    }
    private static bool MatchesDirectChat(StoredAccountState account, ControlChainState own, ControlChainState peer,
        byte[] peerId, byte[] groupId) =>
        !account.IsRetired && !account.IsFrozenEquivocation &&
        account.AccountId.AsSpan().SequenceEqual(own.AccountId) &&
        account.ControlChainHeadDigest.AsSpan().SequenceEqual(own.HeadDigest) &&
        own.IsAuthorizedMlsLeaf(account.MlsSigningPublicKey, account.OwnDeviceId) &&
        peer.AccountId.AsSpan().SequenceEqual(peerId) && !peerId.AsSpan().SequenceEqual(account.AccountId) &&
        groupId.AsSpan().SequenceEqual(PairingCeremony.DeriveCanonicalDirectGroupId(account.AccountId, peerId,own.RecoveryGeneration,peer.RecoveryGeneration));

    public async Task<int> RetryPendingOutboxAsync(
        ControlChainState ownChain,
        ControlChainState peerChain,
        FreshnessDecision ownProof,
        FreshnessDecision peerProof,
        long nowUnixSeconds,
        CancellationToken ct = default)
    {
        StoredOutboxAttempt[] pending;
        await writerGate.WaitAsync(ct).ConfigureAwait(false);
        StoredAccountState? account = null;
        try
        {
            account = vault.LoadAccountState();
            var contact = vault.FindContact(peerChain.AccountId);
            if (account is null || contact?.Trust is not (FriendTrustState.Verified or FriendTrustState.Pinned) ||
                !contact.RecoveryPublicKey.AsSpan().SequenceEqual(peerChain.RootIdentityMaterial) ||
                !ownProof.IsCurrentFor(ownChain, nowUnixSeconds) || !peerProof.IsCurrentFor(peerChain, nowUnixSeconds) ||
                ownProof.WitnessTimestamp < account.HighWaterWitnessTimestamp ||
                !MatchesDurablePeerAuthority(vault, peerChain, peerProof))
                return 0;

            var groupId = PairingCeremony.DeriveCanonicalDirectGroupId(account.AccountId, contact.AccountId,ownChain.RecoveryGeneration,peerChain.RecoveryGeneration);
            if (!MatchesDirectChat(account, ownChain, peerChain, contact.AccountId, groupId))
                return 0;

            vault.PurgeExpiredPreviousReceiveStates(
                Math.Max(nowUnixSeconds, Math.Max(ownProof.WitnessTimestamp, peerProof.WitnessTimestamp)),
                nowUnixSeconds);
            vault.ReconcileRevokedTargets(contact.AccountId, peerChain,ownChain);

            using var session = vault.LoadMlsGroupSession(groupId);
            if (session is null || !MatchesOwnLeaf(session, account) ||
                vault.HasPendingGroupAdvance(groupId) ||
                vault.HasBlockingHandshakeGap(groupId, session.GroupContext.Epoch) ||
                !ValidateGroupMembershipAgainstRosters(session, ownChain, peerChain, out _))
                return 0;

            SealWaitingReceipts(groupId, account, ownChain, peerChain, ownProof, peerProof, nowUnixSeconds);
            pending = vault.GetPendingOutboxAttempts(contact.AccountId, nowUnixSeconds)
                .Where(a => a.GroupId.AsSpan().SequenceEqual(groupId) &&
                    (a.IsSibling?ownChain:peerChain).ActiveDevices.Any(d => d.DeviceId.AsSpan().SequenceEqual(a.TargetDeviceId)))
                .ToArray();
        }
        finally
        {
            ClearAccountSecrets(account);
            writerGate.Release();
        }

        if (pending.Length > 0)
            await DispatchOutboxAttemptsAsync(pending, ownChain, peerChain, ownProof, peerProof, nowUnixSeconds, ct).ConfigureAwait(false);
        return pending.Length;
    }

    // Receipts for messages that arrived while the group was changing.
    private void SealWaitingReceipts(byte[] groupId, StoredAccountState account, ControlChainState ownChain,
        ControlChainState peerChain, FreshnessDecision ownProof, FreshnessDecision peerProof, long nowUnixSeconds)
    {
        var waiting = vault.ReadReceiptsWithoutAttempts(Convert.ToHexString(groupId));
        if (waiting.Count == 0) return;
        using var loaded = vault.LoadMlsGroupSessionWithDigest(groupId);
        if (loaded is null || loaded.Session.IsOwnApplicationSenderExhausted) return;
        var attempts = waiting.SelectMany(receipt => SealReceipt(loaded.Session, ownChain, peerChain,
            account.OwnDeviceId, receipt.EventId, receipt.TargetEventId, nowUnixSeconds)).ToArray();
        vault.CommitReceiptAttempts(attempts, waiting.Count, loaded.Session, nowUnixSeconds, new DirectAuthorityGuard(
            account.AccountId, ownChain.HeadDigest, peerChain.AccountId, peerChain.HeadDigest,
            peerChain.RootIdentityMaterial, ownProof.WitnessTimestamp, peerProof.WitnessTimestamp), loaded.Token);
    }

    public async Task<int> ReceivePendingAsync(
        string chatId,
        byte[] groupId,
        ControlChainState ownChain,
        ControlChainState peerChain,
        FreshnessDecision ownProof,
        FreshnessDecision peerProof,
        long afterSequence,
        long nowUnixSeconds,
        CancellationToken ct = default)
    {
        var peer = new PeerMessagingContext(chatId, groupId, peerChain, peerProof);
        var result = await ReceiveInboxCoreAsync(
            ownChain,
            [peer],
            ownProof,
            afterSequenceOverride: afterSequence,
            quarantineUnknownGroups: false,
            nowUnixSeconds,
            ct).ConfigureAwait(false);
        return result.ProcessedCount;
    }

    internal Task<InboxDrainResult> DrainDirectEpochAsync(string chatId, byte[] groupId,
        ControlChainState ownChain, ControlChainState peerChain, FreshnessDecision ownProof,
        FreshnessDecision peerProof, long nowUnixSeconds, CancellationToken ct) =>
        DrainDirectEpochsAsync(ownChain, [new PeerMessagingContext(chatId, groupId, peerChain, peerProof)],
            ownProof, nowUnixSeconds, ct);

    internal Task<InboxDrainResult> DrainDirectEpochsAsync(ControlChainState ownChain,
        IReadOnlyList<PeerMessagingContext> peers, FreshnessDecision ownProof, long nowUnixSeconds, CancellationToken ct) =>
        ReceiveInboxCoreAsync(ownChain, peers, ownProof, 0, false, nowUnixSeconds, ct,
            maxPages: MaxPagesBeforeAdvance, beforeAdvance: true);

    public Task<InboxDrainResult> ReceiveInboxAsync(
        ControlChainState ownChain,
        IReadOnlyList<PeerMessagingContext> peers,
        FreshnessDecision ownProof,
        long nowUnixSeconds,
        CancellationToken ct = default) =>
        ReceiveInboxCoreAsync(
            ownChain,
            peers,
            ownProof,
            afterSequenceOverride: null,
            quarantineUnknownGroups: true,
            nowUnixSeconds,
            ct);

    private async Task<InboxDrainResult> ReceiveInboxCoreAsync(
        ControlChainState ownChain,
        IReadOnlyList<PeerMessagingContext> peers,
        FreshnessDecision ownProof,
        long? afterSequenceOverride,
        bool quarantineUnknownGroups,
        long nowUnixSeconds,
        CancellationToken ct,
        int maxPages = MaxPagesPerDrain,
        bool beforeAdvance = false)
    {
        if (nowUnixSeconds < 0)
            return new InboxDrainResult(0, 0, 0);

        byte[] ownDeviceId;
        long cursor;
        HashSet<(string GroupIdHex, ulong Epoch)> purgedExpired;
        var peersByGroup = new Dictionary<string, PeerMessagingContext>(StringComparer.Ordinal);

        await writerGate.WaitAsync(ct).ConfigureAwait(false);
        StoredAccountState? initialAccount = null;
        try
        {
            initialAccount = vault.LoadAccountState() ?? throw new InvalidOperationException("Account not initialized.");
            if (initialAccount.IsRetired || initialAccount.IsFrozenEquivocation || ownChain.IsRetired || ownChain.IsFrozenEquivocation)
                return new InboxDrainResult(0, 0, 0);

            if (!initialAccount.AccountId.AsSpan().SequenceEqual(ownChain.AccountId) ||
                !initialAccount.ControlChainHeadDigest.AsSpan().SequenceEqual(ownChain.HeadDigest) ||
                !ownChain.IsAuthorizedMlsLeaf(initialAccount.MlsSigningPublicKey, initialAccount.OwnDeviceId) ||
                !ownProof.IsCurrentFor(ownChain, nowUnixSeconds) ||
                ownProof.WitnessTimestamp < initialAccount.HighWaterWitnessTimestamp)
                return new InboxDrainResult(0, 0, 0);

            long maxWitnessTs = ownProof.WitnessTimestamp;
            foreach (var p in peers)
            {
                var contact = vault.FindContact(p.PeerChain.AccountId);
                if (contact is null) continue;
                if (!contact.RecoveryPublicKey.AsSpan().SequenceEqual(p.PeerChain.RootIdentityMaterial)) continue;
                if (!MatchesDirectChat(initialAccount, ownChain, p.PeerChain, contact.AccountId, p.GroupId)) continue;
                if (!p.PeerProof.IsCurrentFor(p.PeerChain, nowUnixSeconds)) continue;
                if (!MatchesDurablePeerAuthority(vault, p.PeerChain, p.PeerProof)) continue;
                maxWitnessTs = Math.Max(maxWitnessTs, p.PeerProof.WitnessTimestamp);
                peersByGroup[Convert.ToHexString(p.GroupId)] = p;
            }

            purgedExpired = vault.PurgeExpiredPreviousReceiveStates(Math.Max(nowUnixSeconds, maxWitnessTs), nowUnixSeconds);

            if (peersByGroup.Count == 0 && !quarantineUnknownGroups)
                return new InboxDrainResult(0, 0, 0);

            ownDeviceId = initialAccount.OwnDeviceId.ToArray();
            cursor = afterSequenceOverride ?? 0;
        }
        finally
        {
            ClearAccountSecrets(initialAccount);
            writerGate.Release();
        }

        int processed = 0;
        int quarantined = 0;
        int deferred = 0;
        int gaps = 0;
        int unsupported = 0;
        long highestContiguousAcked = cursor;
        bool sawSkippedDeferred = false;
        bool exhaustedScanBudget = false;

        for (int page = 0; page < maxPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            long pageStartCursor = cursor;
            var envelopes = await transport.PullInboxAsync(ownDeviceId, cursor, PullBatchLimit, ct).ConfigureAwait(false);
            if (envelopes.Count == 0) break;

            var ackIds = new List<byte[]>(envelopes.Count);
            int acceptedAtPageStart = processed + unsupported;
            List<RelayEnvelope>? ratchetRetries = null;
            for (int index = 0; index < envelopes.Count + (ratchetRetries?.Count ?? 0); index++)
            {
                bool retrying = index >= envelopes.Count;
                if (retrying && processed + unsupported == acceptedAtPageStart) break;
                var env = retrying ? ratchetRetries![index - envelopes.Count] : envelopes[index];
                if (retrying)
                {
                    deferred--;
                    gaps--;
                }
                ct.ThrowIfCancellationRequested();
                if (env.DeliveryId.Length != 16 || env.Sequence <= 0)
                    throw new InvalidDataException("Invalid relay envelope metadata.");
                cursor = Math.Max(cursor, env.Sequence);

                if (env.Ciphertext.Length is < 1 or > MaxEnvelopeCiphertextBytes ||
                    env.Digest.Length != 48 ||
                    !CryptographicOperations.FixedTimeEquals(SHA384.HashData(env.Ciphertext), env.Digest))
                {
                    string reason = env.Ciphertext.Length > MaxEnvelopeCiphertextBytes ? "oversized_envelope" : "corrupt_digest";
                    byte[] boundedDigest = env.Digest.Length == 48 ? env.Digest : SHA384.HashData(env.Digest);
                    await writerGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        vault.RecordQuarantinedEnvelope(env.DeliveryId, null, boundedDigest, env.Sequence, reason, nowUnixSeconds);
                    }
                    finally { writerGate.Release(); }
                    AddAckIfMissing(ackIds, env.DeliveryId);
                    quarantined++;
                    if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                    continue;
                }

                if (!PrivateMessage.TryPeekHeader(env.Ciphertext, out byte[] envGroupId, out ulong envEpoch, out ContentType envContentType))
                {
                    await writerGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        vault.RecordQuarantinedEnvelope(env.DeliveryId, null, env.Digest, env.Sequence, "malformed_mls", nowUnixSeconds);
                    }
                    finally { writerGate.Release(); }
                    AddAckIfMissing(ackIds, env.DeliveryId);
                    quarantined++;
                    if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                    continue;
                }

                string gidHex = Convert.ToHexString(envGroupId);

                await writerGate.WaitAsync(ct).ConfigureAwait(false);
                StoredAccountState? currentAcct = null;
                try
                {
                    var dedup = vault.ClassifyDelivery(env.DeliveryId, envGroupId, env.Digest);
                    if (dedup == DeliveryDedupStatus.AlreadyProcessedSameDigest)
                    {
                        AddAckIfMissing(ackIds, env.DeliveryId);
                        if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                        continue;
                    }
                    if (dedup == DeliveryDedupStatus.DigestOrGroupConflict)
                    {
                        quarantined++;
                        AddAckIfMissing(ackIds, env.DeliveryId);
                        if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                        continue;
                    }

                    if (!peersByGroup.TryGetValue(gidHex, out var peerCtx))
                    {
                        if (quarantineUnknownGroups && !vault.HasMlsGroupSession(envGroupId))
                        {
                            vault.RecordQuarantinedEnvelope(env.DeliveryId, envGroupId, env.Digest, env.Sequence, "unknown_group", nowUnixSeconds);
                            AddAckIfMissing(ackIds, env.DeliveryId);
                            quarantined++;
                            if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                        }
                        else
                        {
                            sawSkippedDeferred = true;
                            deferred++;
                        }
                        continue;
                    }

                    currentAcct = vault.LoadAccountState();
                    var contact = vault.FindContact(peerCtx.PeerChain.AccountId);
                    if (currentAcct is null || contact is null ||
                        !contact.RecoveryPublicKey.AsSpan().SequenceEqual(peerCtx.PeerChain.RootIdentityMaterial) ||
                        !MatchesDirectChat(currentAcct, ownChain, peerCtx.PeerChain, contact.AccountId, envGroupId) ||
                        !ownProof.IsCurrentFor(ownChain, nowUnixSeconds) ||
                        !peerCtx.PeerProof.IsCurrentFor(peerCtx.PeerChain, nowUnixSeconds) ||
                        ownProof.WitnessTimestamp < currentAcct.HighWaterWitnessTimestamp ||
                        !MatchesDurablePeerAuthority(vault, peerCtx.PeerChain, peerCtx.PeerProof))
                    {
                        sawSkippedDeferred = true;
                        deferred++;
                        continue;
                    }

                    if (contact.Trust == FriendTrustState.Blocked)
                    {
                        vault.InvalidatePreviousReceiveState(envGroupId, nowUnixSeconds);
                        vault.RecordQuarantinedEnvelope(env.DeliveryId, envGroupId, env.Digest, env.Sequence, "blocked_contact", nowUnixSeconds);
                        AddAckIfMissing(ackIds, env.DeliveryId);
                        quarantined++;
                        if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                        continue;
                    }

                    if (contact.Trust is not (FriendTrustState.Verified or FriendTrustState.Pinned))
                    {
                        sawSkippedDeferred = true;
                        deferred++;
                        continue;
                    }

                    using var loaded = vault.LoadMlsGroupSessionWithDigest(envGroupId);
                    if (loaded is null)
                    {
                        if (quarantineUnknownGroups)
                        {
                            vault.RecordQuarantinedEnvelope(env.DeliveryId, envGroupId, env.Digest, env.Sequence, "missing_session", nowUnixSeconds);
                            AddAckIfMissing(ackIds, env.DeliveryId);
                            quarantined++;
                            if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                        }
                        else
                        {
                            sawSkippedDeferred = true;
                            deferred++;
                        }
                        continue;
                    }

                    var session = loaded.Session;
                    if (!MatchesOwnLeaf(session, currentAcct))
                    {
                        vault.InvalidatePreviousReceiveState(envGroupId, nowUnixSeconds);
                        sawSkippedDeferred = true;
                        deferred++;
                        continue;
                    }

                    if (vault.HasPendingGroupAdvance(envGroupId) || envEpoch > session.GroupContext.Epoch)
                    {
                        sawSkippedDeferred = true;
                        deferred++;
                        continue;
                    }

                    // Handshake messages advance only through the ordered epoch path; reject before
                    // opening so a copied Commit in the inbox cannot consume the handshake ratchet
                    // or force loading retained previous-epoch state.
                    if (envContentType != ContentType.Application)
                    {
                        string status = envEpoch < session.GroupContext.Epoch ? "old_epoch_handshake" : "unordered_handshake";
                        vault.RecordQuarantinedEnvelope(env.DeliveryId, envGroupId, env.Digest, env.Sequence, status, nowUnixSeconds);
                        AddAckIfMissing(ackIds, env.DeliveryId);
                        quarantined++;
                        if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                        continue;
                    }

                    var rosterStatus = ClassifyGroupMembershipAgainstRosters(session, ownChain, peerCtx.PeerChain, out _);
                    if (rosterStatus == GroupRosterStatus.UnauthorizedOrInvalid)
                    {
                        vault.InvalidatePreviousReceiveState(envGroupId, nowUnixSeconds);
                        vault.RecordQuarantinedEnvelope(env.DeliveryId, envGroupId, env.Digest, env.Sequence, "unauthorized_sender", nowUnixSeconds);
                        AddAckIfMissing(ackIds, env.DeliveryId);
                        quarantined++;
                        if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                        continue;
                    }

                    long witnessFloor = Math.Max(ownProof.WitnessTimestamp, peerCtx.PeerProof.WitnessTimestamp);
                    if (envEpoch < session.GroupContext.Epoch)
                    {
                        if (session.GroupContext.Epoch == 0 || envEpoch != session.GroupContext.Epoch - 1)
                        {
                            vault.RecordQuarantinedEnvelopeWithGap(
                                env.DeliveryId, envGroupId, env.Digest, env.Sequence, "unavailable_epoch",
                                envEpoch, null, ReceiveGapKind.UnavailableEpoch, null, null, 1,
                                requiresRejoin: false, isAuthenticated: false, nowUnixSeconds, accumulateCount: true);
                            AddAckIfMissing(ackIds, env.DeliveryId);
                            quarantined++;
                            gaps++;
                            if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                            continue;
                        }

                        var loadStatus = vault.TryAttachPreviousReceiveState(session, nowUnixSeconds, witnessFloor, out byte[]? prevDigest);
                        if (loadStatus == PreviousReceiveLoadStatus.ClockRollback)
                        {
                            sawSkippedDeferred = true;
                            deferred++;
                            continue;
                        }

                        if (loadStatus != PreviousReceiveLoadStatus.Attached)
                        {
                            bool wasExpired = loadStatus == PreviousReceiveLoadStatus.Expired ||
                                              purgedExpired.Contains((gidHex, envEpoch));
                            bool wasInvalid = loadStatus == PreviousReceiveLoadStatus.Invalid;
                            if (wasInvalid)
                            {
                                // TryAttachPreviousReceiveState already purged the row and recorded CorruptPreviousEpoch.
                                vault.RecordQuarantinedEnvelope(env.DeliveryId, envGroupId, env.Digest, env.Sequence,
                                    "corrupt_previous_epoch", nowUnixSeconds);
                            }
                            else
                            {
                                string status = wasExpired ? "expired_previous_epoch" : "unavailable_epoch";
                                var gapKind = wasExpired ? ReceiveGapKind.ExpiredPreviousEpoch : ReceiveGapKind.UnavailableEpoch;
                                vault.RecordQuarantinedEnvelopeWithGap(
                                    env.DeliveryId, envGroupId, env.Digest, env.Sequence, status,
                                    envEpoch, null, gapKind, null, null, 1,
                                    requiresRejoin: false, isAuthenticated: false, nowUnixSeconds,
                                    accumulateCount: true);
                            }
                            AddAckIfMissing(ackIds, env.DeliveryId);
                            quarantined++;
                            gaps++;
                            if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                            continue;
                        }

                        loaded.PreviousDigest = prevDigest;
                    }

                    int maxAdditional = vault.GetRemainingSavedKeyBudget(envGroupId, session);
                    var open = session.TryOpenPrivateMessageForReceive(env.Ciphertext, nowUnixSeconds, maxAdditional);
                    if (open.Status != MlsOpenStatus.Opened)
                    {
                        if (open.Status == MlsOpenStatus.ClockRollback)
                        {
                            sawSkippedDeferred = true;
                            deferred++;
                            continue;
                        }

                        if (open.Status == MlsOpenStatus.EpochUnavailable)
                        {
                            vault.RecordQuarantinedEnvelopeWithGap(
                                env.DeliveryId, envGroupId, env.Digest, env.Sequence, "unavailable_epoch",
                                envEpoch, null, ReceiveGapKind.UnavailableEpoch, null, null, 1,
                                requiresRejoin: false, isAuthenticated: false, nowUnixSeconds, accumulateCount: true);
                            AddAckIfMissing(ackIds, env.DeliveryId);
                            quarantined++;
                            gaps++;
                            if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                            continue;
                        }

                        if (open.Status == MlsOpenStatus.RatchetRejected && open.RatchetFailure is { } rf)
                        {
                            if (rf.Kind == MlsRatchetFailureKind.ReplayOrConsumed)
                            {
                                vault.RecordQuarantinedEnvelope(env.DeliveryId, envGroupId, env.Digest, env.Sequence, "replayed_mls", nowUnixSeconds);
                                AddAckIfMissing(ackIds, env.DeliveryId);
                                quarantined++;
                                if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                                continue;
                            }

                            if (rf.Kind == MlsRatchetFailureKind.GenerationExhausted)
                            {
                                vault.RecordQuarantinedEnvelopeWithGap(
                                    env.DeliveryId, envGroupId, env.Digest, env.Sequence, "generation_exhausted",
                                    rf.Epoch, rf.SenderLeaf, ReceiveGapKind.GenerationExhausted,
                                    rf.ExpectedGeneration, rf.ReceivedGeneration, 1,
                                    requiresRejoin: false, isAuthenticated: false, nowUnixSeconds);
                                AddAckIfMissing(ackIds, env.DeliveryId);
                                quarantined++;
                                gaps++;
                                if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                                continue;
                            }

                            // Sender data alone does not establish who signed the message.
                            bool isForwardSkip = rf.Kind == MlsRatchetFailureKind.ForwardSkipExceeded;
                            uint toGen = rf.ReceivedGeneration > 0 ? rf.ReceivedGeneration - 1 : 0;
                            long missing = (long)rf.ReceivedGeneration - rf.ExpectedGeneration;
                            vault.RecordReceiveGap(
                                envGroupId, rf.Epoch, rf.SenderLeaf,
                                isForwardSkip ? ReceiveGapKind.ForwardSkipExceeded : ReceiveGapKind.SkippedKeyBudgetExhausted,
                                rf.ExpectedGeneration, toGen, missing,
                                requiresRejoin: false, isAuthenticated: false, nowUnixSeconds);
                            if (!retrying && (ratchetRetries?.Count ?? 0) < PullBatchLimit)
                                (ratchetRetries ??= []).Add(env);
                            sawSkippedDeferred = true;
                            deferred++;
                            gaps++;
                            continue;
                        }

                        vault.RecordQuarantinedEnvelope(env.DeliveryId, envGroupId, env.Digest, env.Sequence, "unreadable_mls", nowUnixSeconds);
                        AddAckIfMissing(ackIds, env.DeliveryId);
                        quarantined++;
                        if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                        continue;
                    }

                    var ac = open.Content!;
                    var meta = open.Metadata;
                    byte[]? rawApp = ac.Content.ApplicationData;
                    AuthenticatedAppEvent? appEvent = null;
                    try
                    {
                        if (ac.Content.ContentType != ContentType.Application || rawApp is null ||
                            ac.Content.Sender.Type != SenderType.Member || ac.Content.Sender.LeafIndex is not uint senderLeaf ||
                            senderLeaf == session.OwnLeafIndex || session.Tree.GetLeaf(checked((int)senderLeaf)) is not { } leaf)
                        {
                            vault.RecordQuarantinedEnvelope(env.DeliveryId, envGroupId, env.Digest, env.Sequence, "unauthorized_sender", nowUnixSeconds);
                            AddAckIfMissing(ackIds, env.DeliveryId);
                            quarantined++;
                            if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                            continue;
                        }

                        bool sibling = ownChain.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity) &&
                                       !leaf.Credential.Identity.AsSpan().SequenceEqual(currentAcct.OwnDeviceId);
                        var senderChain = sibling ? ownChain : peerCtx.PeerChain;
                        if (!senderChain.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity))
                        {
                            vault.RecordQuarantinedEnvelope(env.DeliveryId, envGroupId, env.Digest, env.Sequence, "unauthorized_sender", nowUnixSeconds);
                            AddAckIfMissing(ackIds, env.DeliveryId);
                            quarantined++;
                            if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                            continue;
                        }

                        var authority = new DirectAuthorityGuard(
                            currentAcct.AccountId, ownChain.HeadDigest,
                            peerCtx.PeerChain.AccountId, peerCtx.PeerChain.HeadDigest,
                            peerCtx.PeerChain.RootIdentityMaterial,
                            ownProof.WitnessTimestamp, peerCtx.PeerProof.WitnessTimestamp);
                        var token = loaded.Token;
                        try
                        {
                            appEvent = AuthenticatedAppEvent.DecodeForReceive(rawApp);
                        }
                        catch (Exception ex) when (UntrustedInput.IsRejection(ex))
                        {
                            appEvent = null;
                        }

                        if (appEvent is null ||
                            !appEvent.AuthorAccountId.AsSpan().SequenceEqual(senderChain.AccountId) ||
                            !appEvent.AuthorDeviceId.AsSpan().SequenceEqual(leaf.Credential.Identity) ||
                            !appEvent.ConversationGroupId.AsSpan().SequenceEqual(envGroupId))
                        {
                            string reason = appEvent is null ? "malformed_event" : "mismatched_event_identity";
                            if (vault.CommitUnsupportedEvent(
                                    env.DeliveryId, env.Digest, env.Sequence, peerCtx.ChatId,
                                    leaf.Credential.Identity, null, null, reason,
                                    session, meta, nowUnixSeconds, authority, token))
                            {
                                unsupported++;
                                quarantined++;
                            }
                            AddAckIfMissing(ackIds, env.DeliveryId);
                            if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                            continue;
                        }

                        // Vault commits intentionally stay outside the MLS/decode error handlers so
                        // a failed or interrupted write rolls back and is never acknowledged.
                        if (appEvent.Kind == ApplicationEventKind.DeliveryReceipt && appEvent.TargetEventId is not null)
                        {
                            bool committedReceipt = vault.CommitReceipt(
                                env.DeliveryId, env.Digest, env.Sequence,
                                appEvent.TargetEventId, peerCtx.ChatId,
                                appEvent.AuthorDeviceId, session, meta, nowUnixSeconds,
                                authority, token, isSibling: sibling);
                            AddAckIfMissing(ackIds, env.DeliveryId);
                            if (committedReceipt) processed++;
                            if (meta.SkippedCount > 0) gaps++;
                            if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                            continue;
                        }

                        if (appEvent.Kind == ApplicationEventKind.TypingIndicator)
                        {
                            bool isTyping = appEvent.BinaryPayload is { Length: > 0 } && appEvent.BinaryPayload[0] != 0;
                            string senderHex = Convert.ToHexString(appEvent.AuthorAccountId);
                            if (vault.CommitEphemeralEvent(env.DeliveryId, env.Digest, env.Sequence, "typing",
                                    session, meta, nowUnixSeconds, authority, token))
                            {
                                OnTypingReceived?.Invoke(peerCtx.ChatId, senderHex, isTyping);
                                processed++;
                            }
                            if (meta.SkippedCount > 0) gaps++;
                            AddAckIfMissing(ackIds, env.DeliveryId);
                            if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                            continue;
                        }

                        if (appEvent.Kind == ApplicationEventKind.GroupTypingIndicator)
                        {
                            var notify = OnGroupTypingReceived;
                            GroupTypingSignal scope = default;
                            bool mayDisplay = notify is not null && !sibling &&
                                GroupTypingSignal.IsCurrent(appEvent, DateTimeOffset.UtcNow.ToUnixTimeSeconds()) &&
                                GroupTypingSignal.TryDecode(appEvent.BinaryPayload, out scope);
                            bool accepted = false;
                            Action<SqliteConnection, SqliteTransaction>? checkRoster = mayDisplay
                                ? (conn, tx) => accepted = EncryptedVault.CanUseGroupTyping(conn, tx, scope,
                                    ownChain.AccountId, appEvent.AuthorAccountId)
                                : null;
                            if (vault.CommitEphemeralEvent(env.DeliveryId, env.Digest, env.Sequence, "group_typing",
                                    session, meta, nowUnixSeconds, authority, token, onCommit: checkRoster))
                            {
                                if (accepted)
                                    notify?.Invoke(scope.ChatId, Convert.ToHexString(appEvent.AuthorAccountId),
                                        appEvent.ExpiresAtUnixSeconds.GetValueOrDefault());
                                processed++;
                            }
                            if (meta.SkippedCount > 0) gaps++;
                            AddAckIfMissing(ackIds, env.DeliveryId);
                            if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                            continue;
                        }

                        if (appEvent.Kind == ApplicationEventKind.PresencePing)
                        {
                            string senderHex = Convert.ToHexString(appEvent.AuthorAccountId);
                            if (vault.CommitEphemeralEvent(env.DeliveryId, env.Digest, env.Sequence, "presence",
                                    session, meta, nowUnixSeconds, authority, token))
                            {
                                OnPresencePingReceived?.Invoke(senderHex);
                                processed++;
                            }
                            if (meta.SkippedCount > 0) gaps++;
                            AddAckIfMissing(ackIds, env.DeliveryId);
                            if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                            continue;
                        }

                        if (appEvent.Kind == ApplicationEventKind.ProfileUpdate && appEvent.BinaryPayload is not null)
                        {
                            ProfileUpdatePayload? profile = null;
                            try { profile = ProfileUpdatePayload.Decode(appEvent.BinaryPayload); }
                            catch (InvalidDataException) { }
                            string senderHex = Convert.ToHexString(appEvent.AuthorAccountId);
                            if (profile is not null)
                            {
                                bool applied = false;
                                if (vault.CommitEphemeralEvent(env.DeliveryId, env.Digest, env.Sequence, "profile",
                                        session, meta, nowUnixSeconds, authority, token,
                                        onCommit: (conn, tx) =>
                                        {
                                            applied = vault.TryUpsertPeerProfileInTx(conn, tx,
                                                appEvent.AuthorAccountId, profile.Revision, profile.DisplayName,
                                                profile.AvatarBytes, profile.AvatarSha256, profile.Visibility, nowUnixSeconds);
                                        }))
                                {
                                    processed++;
                                }
                                if (applied) OnProfileUpdated?.Invoke(senderHex, profile.Revision);
                            }
                            else
                            {
                                vault.CommitUnsupportedEvent(env.DeliveryId, env.Digest, env.Sequence, peerCtx.ChatId,
                                    leaf.Credential.Identity, appEvent.EventId, (int)appEvent.Kind, "invalid_profile_update",
                                    session, meta, nowUnixSeconds, authority, token);
                                unsupported++;
                                quarantined++;
                            }
                            if (meta.SkippedCount > 0) gaps++;
                            AddAckIfMissing(ackIds, env.DeliveryId);
                            if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                            continue;
                        }

                        if (appEvent.Kind == ApplicationEventKind.GroupMeta && appEvent.BinaryPayload is not null)
                        {
                            GroupMetaPayload? gm = null;
                            try { gm = GroupMetaPayload.Decode(appEvent.BinaryPayload); }
                            catch (InvalidDataException) { }
                            if (gm is not null)
                            {
                                if (gm.GroupId is { Length: 32 } targetGroupId)
                                {
                                    bool updated = false;
                                    if (vault.CommitEphemeralEvent(env.DeliveryId, env.Digest, env.Sequence, "group_meta",
                                            session, meta, nowUnixSeconds, authority, token,
                                            onCommit: (conn, tx) =>
                                            {
                                                updated = vault.UpsertRemoteGroupMetaInTx(conn, tx, targetGroupId, gm.Title, gm.Revision,
                                                    gm.MemberIds, gm.AdminIds, appEvent.AuthorAccountId, nowUnixSeconds);
                                            }))
                                    {
                                        if (updated) OnGroupMetaUpdated?.Invoke(Convert.ToHexString(targetGroupId));
                                        processed++;
                                    }
                                }
                            }
                            else
                            {
                                vault.CommitUnsupportedEvent(env.DeliveryId, env.Digest, env.Sequence, peerCtx.ChatId,
                                    leaf.Credential.Identity, appEvent.EventId, (int)appEvent.Kind, "invalid_group_meta",
                                    session, meta, nowUnixSeconds, authority, token);
                                unsupported++;
                                quarantined++;
                            }
                            if (meta.SkippedCount > 0) gaps++;
                            AddAckIfMissing(ackIds, env.DeliveryId);
                            if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                            continue;
                        }

                        if (appEvent.Kind == ApplicationEventKind.GroupMessage && appEvent.BinaryPayload is not null)
                        {
                            GroupMessagePayload? msg = null;
                            try { msg = GroupMessagePayload.Decode(appEvent.BinaryPayload); }
                            catch (InvalidDataException) { }
                            if (msg is not null)
                            {
                                string groupChatId = Convert.ToHexString(msg.GroupId);
                                bool updated = false;
                                bool notify = false;
                                // Bound peer-supplied timestamps so one member cannot pin messages far in the past or future.
                                long sentAt = Math.Clamp(msg.SentAtUnixSeconds, nowUnixSeconds - 3600, nowUnixSeconds + 300);
                                if (vault.CommitEphemeralEvent(env.DeliveryId, env.Digest, env.Sequence, "group_msg",
                                        session, meta, nowUnixSeconds, authority, token,
                                        onCommit: (conn, tx) =>
                                        {
                                            if (!EncryptedVault.IsGroupConversationInTx(conn, tx, groupChatId) ||
                                                !EncryptedVault.IsGroupMemberInTx(conn, tx, groupChatId, appEvent.AuthorAccountId))
                                                return;
                                            try
                                            {
                                                if (msg.Action == GroupMessageAction.Text)
                                                {
                                                    updated = EncryptedVault.AppendLocalGroupTextMessageInTx(conn, tx, groupChatId, appEvent.AuthorAccountId,
                                                        msg.BodyText, msg.ReplyToId, sentAt, isOwn: false, msg.EventId);
                                                    notify = updated && !sibling;
                                                }
                                                else if (msg.TargetEventId is { Length: > 0 } targetId)
                                                {
                                                    updated = vault.ApplyRemoteGroupMessageControlInTx(conn, tx, groupChatId, appEvent.AuthorAccountId,
                                                        targetId, msg.Action, msg.BodyText, msg.EditRevision, msg.EventId, sentAt);
                                                }
                                            }
                                            catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
                                            {
                                                System.Diagnostics.Trace.TraceWarning($"Ignored malformed group message ({ex.GetType().Name}).");
                                            }
                                        }))
                                {
                                    if (notify) vault.NoteNewMessage(groupChatId);
                                    if (updated) OnGroupMetaUpdated?.Invoke(groupChatId);
                                    processed++;
                                }
                            }
                            else
                            {
                                vault.CommitUnsupportedEvent(env.DeliveryId, env.Digest, env.Sequence, peerCtx.ChatId,
                                    leaf.Credential.Identity, appEvent.EventId, (int)appEvent.Kind, "invalid_group_message",
                                    session, meta, nowUnixSeconds, authority, token);
                                unsupported++;
                                quarantined++;
                            }
                            if (meta.SkippedCount > 0) gaps++;
                            AddAckIfMissing(ackIds, env.DeliveryId);
                            if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                            continue;
                        }

                        if (appEvent is { TargetEventId: not null, Kind: ApplicationEventKind.EditMessage or
                                ApplicationEventKind.WithdrawMessage or ApplicationEventKind.Reaction })
                        {
                            bool reaction = appEvent.Kind == ApplicationEventKind.Reaction;
                            if (vault.CommitMessageChange(env.DeliveryId, env.Digest, env.Sequence, peerCtx.ChatId,
                                    appEvent.AuthorAccountId, appEvent.Kind, appEvent.TargetEventId, appEvent.BodyText,
                                    reaction ? Math.Max(appEvent.CreatedAtUnixSeconds, appEvent.LogicalSequence) : appEvent.LogicalSequence,
                                    appEvent.EventId, reaction ? nowUnixSeconds : appEvent.CreatedAtUnixSeconds,
                                    session, meta, nowUnixSeconds, authority, token))
                                processed++;
                            if (meta.SkippedCount > 0) gaps++;
                            AddAckIfMissing(ackIds, env.DeliveryId);
                            if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                            continue;
                        }

                        bool isAttachment = appEvent.Kind is ApplicationEventKind.TextAttachment or ApplicationEventKind.FileAttachment &&
                            appEvent.BinaryPayload is not null && appEvent.BodyText.Length == 0;
                        if (!isAttachment && (appEvent.Kind != ApplicationEventKind.TextMessage ||
                            string.IsNullOrWhiteSpace(appEvent.BodyText) ||
                            appEvent.BinaryPayload is not null))
                        {
                            string reason = !Enum.IsDefined(appEvent.Kind) ? "unknown_event_kind"
                                : appEvent.Kind == ApplicationEventKind.TextMessage ? "invalid_text_payload"
                                : "unsupported_event_kind";
                            if (vault.CommitUnsupportedEvent(
                                    env.DeliveryId, env.Digest, env.Sequence, peerCtx.ChatId,
                                    leaf.Credential.Identity, appEvent.EventId, (int)appEvent.Kind, reason,
                                    session, meta, nowUnixSeconds, authority, token))
                            {
                                unsupported++;
                                quarantined++;
                                if (meta.SkippedCount > 0) gaps++;
                            }
                            AddAckIfMissing(ackIds, env.DeliveryId);
                            if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                            continue;
                        }

                        // Later steps can make this message unreadable, so it is stored now. Its receipt waits for
                        // the last step, because nothing sealed for an earlier one is sent.
                        bool canSealReceipt = !beforeAdvance && rosterStatus == GroupRosterStatus.Exact;
                        if (canSealReceipt && session.IsOwnApplicationSenderExhausted)
                        {
                            vault.RecordReceiveGap(envGroupId, session.GroupContext.Epoch, session.OwnLeafIndex,
                                ReceiveGapKind.GenerationExhausted, uint.MaxValue, uint.MaxValue, 0,
                                requiresRejoin: true, isAuthenticated: true, nowUnixSeconds);
                            sawSkippedDeferred = true;
                            deferred++;
                            gaps++;
                            continue;
                        }

                        var stored = new StoredChatEvent(
                            appEvent.EventId,
                            peerCtx.ChatId,
                            appEvent.AuthorAccountId,
                            appEvent.AuthorDeviceId,
                            appEvent.LogicalSequence,
                            isAttachment ? "attachment" : "text",
                            appEvent.Kind == ApplicationEventKind.FileAttachment
                                ? AttachmentManifest.Describe(appEvent.BinaryPayload!, envGroupId).Info.Name
                                : isAttachment ? "Text file" : appEvent.BodyText,
                            appEvent.TargetEventId,
                            sibling ? MessageDeliveryState.Synced : MessageDeliveryState.Delivered,
                            appEvent.CreatedAtUnixSeconds,
                            appEvent.ExpiresAtUnixSeconds,
                            IsUnread: !sibling,
                            IsDeletedLocal: false);

                        var conversation = new StoredConversation(
                            peerCtx.ChatId, peerCtx.PeerChain.AccountId, envGroupId, false, false, false, nowUnixSeconds);
                        byte[] ownAcctId = currentAcct.AccountId;
                        byte[] ownDevId = currentAcct.OwnDeviceId;
                        string targetEventId = appEvent.EventId;
                        string chatId = peerCtx.ChatId;

                        (StoredChatEvent, List<StoredOutboxAttempt>) SealCurrentEpochReceipt(MlsGroupSession activeSession)
                        {
                            string receiptId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
                            var receiptAttempts = canSealReceipt
                                ? SealReceipt(activeSession, ownChain, peerCtx.PeerChain, ownDevId, receiptId, targetEventId, nowUnixSeconds)
                                : [];
                            var hidden = new StoredChatEvent(
                                receiptId, chatId, ownAcctId, ownDevId,
                                nowUnixSeconds, "receipt", "", targetEventId, MessageDeliveryState.Queued,
                                nowUnixSeconds, null, false, false);
                            return (hidden, receiptAttempts);
                        }

                        var res = vault.CommitReceivedEvent(
                            env.DeliveryId, env.Digest, env.Sequence, conversation, stored,
                            SealCurrentEpochReceipt, session, meta, nowUnixSeconds, authority, token,
                            isAttachment ? appEvent.BinaryPayload : null);
                        AddAckIfMissing(ackIds, env.DeliveryId);
                        if (res == ReceivedCommitResult.Committed) processed++;
                        else if (res is ReceivedCommitResult.Conflict) quarantined++;
                        if (res != ReceivedCommitResult.DuplicateDelivery && meta.SkippedCount > 0) gaps++;
                        if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                    }
                    finally
                    {
                        if (rawApp is not null) CryptographicOperations.ZeroMemory(rawApp);
                        if (appEvent?.BinaryPayload is not null) CryptographicOperations.ZeroMemory(appEvent.BinaryPayload);
                    }
                }
                finally
                {
                    ClearAccountSecrets(currentAcct);
                    writerGate.Release();
                }
            }

            if (ackIds.Count > 0)
            {
                await transport.AckInboxAsync(ownDeviceId, ackIds, ct).ConfigureAwait(false);
                if (highestContiguousAcked > 0)
                {
                    await writerGate.WaitAsync(ct).ConfigureAwait(false);
                    try { vault.AdvanceInboxCursor(ownDeviceId, highestContiguousAcked); }
                    finally { writerGate.Release(); }
                }
            }

            if (cursor <= pageStartCursor)
                break;

            // A byte-limited relay page can be short even with more queued items.
            // Only an empty page proves that this bounded scan reached its end.
            exhaustedScanBudget = page == maxPages - 1;
        }

        return new InboxDrainResult(processed, quarantined, highestContiguousAcked, exhaustedScanBudget, deferred, gaps, unsupported);
    }

    private static bool MatchesDurablePeerAuthority(EncryptedVault vault, ControlChainState peerChain, FreshnessDecision peerProof)
    {
        var checkpoint = vault.ReadPeerCheckpoint(peerChain.AccountId);
        return checkpoint is not null &&
               checkpoint.HeadDigest.AsSpan().SequenceEqual(peerChain.HeadDigest) &&
               peerProof.WitnessTimestamp >= checkpoint.WitnessTimestamp;
    }

    private static bool MatchesOwnLeaf(MlsGroupSession session, StoredAccountState account) =>
        session.OwnLeafIndex < session.Tree.LeafCount &&
        session.Tree.GetLeaf((int)session.OwnLeafIndex) is { } ownLeaf &&
        ownLeaf.Credential.Identity.AsSpan().SequenceEqual(account.OwnDeviceId) &&
        ownLeaf.SignatureKey.AsSpan().SequenceEqual(account.MlsSigningPublicKey);

    private static void ClearAccountSecrets(StoredAccountState? account)
    {
        if (account is null) return;
        CryptographicOperations.ZeroMemory(account.ServiceP256PrivateKey);
        CryptographicOperations.ZeroMemory(account.MlsSigningPrivateSeed);
        CryptographicOperations.ZeroMemory(account.ArchiveWriterPrivateSeed);
        if (account.WrappedAdminPrivateSeed is not null)
            CryptographicOperations.ZeroMemory(account.WrappedAdminPrivateSeed);
    }

    private static void AddAckIfMissing(List<byte[]> ackIds, byte[] deliveryId)
    {
        if (!ackIds.Any(id => id.AsSpan().SequenceEqual(deliveryId)))
            ackIds.Add(deliveryId);
    }

    public static bool ValidateGroupMembershipAgainstRosters(
        MlsGroupSession session,
        ControlChainState ownChain,
        ControlChainState peerChain,
        out string? errorReason) =>
        ClassifyGroupMembershipAgainstRosters(session, ownChain, peerChain, out errorReason) == GroupRosterStatus.Exact;

    internal static GroupRosterStatus ClassifyGroupMembershipAgainstRosters(
        MlsGroupSession session,
        ControlChainState ownChain,
        ControlChainState peerChain,
        out string? errorReason)
    {
        errorReason = null;
        bool holdsRemovedDevice = false;
        var expectedDevices = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in ownChain.ActiveDevices)
            expectedDevices.Add(Convert.ToHexString(d.DeviceId));
        foreach (var d in peerChain.ActiveDevices)
            expectedDevices.Add(Convert.ToHexString(d.DeviceId));

        if (expectedDevices.Count != ownChain.ActiveDevices.Count + peerChain.ActiveDevices.Count)
        {
            errorReason = UnknownDevice;
            return GroupRosterStatus.UnauthorizedOrInvalid;
        }

        var actualDevices = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < session.Tree.LeafCount; i++)
        {
            var leaf = session.Tree.GetLeaf(i);
            if (leaf is null) continue;

            bool authorized = ownChain.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity) ||
                              peerChain.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity);
            if (!authorized)
            {
                errorReason = "This chat is removing an old device. Try again in a moment.";
                if (!ownChain.IsPastOrPresentMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity) &&
                    !peerChain.IsPastOrPresentMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity))
                {
                    errorReason = UnknownDevice;
                    return GroupRosterStatus.UnauthorizedOrInvalid;
                }
                holdsRemovedDevice = true;
            }
            if (!actualDevices.Add(Convert.ToHexString(leaf.Credential.Identity)))
            {
                errorReason = UnknownDevice;
                return GroupRosterStatus.UnauthorizedOrInvalid;
            }
        }

        if (holdsRemovedDevice) return GroupRosterStatus.Changing;
        if (!actualDevices.SetEquals(expectedDevices))
        {
            errorReason = "A new device is still joining this chat. Try again in a moment.";
            return GroupRosterStatus.Changing;
        }

        return GroupRosterStatus.Exact;
    }

    public static bool ShouldHealGroup(int sentSinceUpdate, long lastUpdateUnixSeconds, long nowUnixSeconds) =>
        sentSinceUpdate >= HealingEventCadence || (nowUnixSeconds - lastUpdateUnixSeconds) >= HealingTimeCadenceSeconds;

    private async Task<MessageDeliveryState> DispatchOutboxAttemptsAsync(
        IReadOnlyList<StoredOutboxAttempt> attempts,
        ControlChainState ownChain,
        ControlChainState peerChain,
        FreshnessDecision ownProof,
        FreshnessDecision peerProof,
        long nowUnixSeconds,
        CancellationToken ct)
    {
        bool anyAccepted = false;
        bool anyPending = false;
        bool uncertain = false;
        bool conflict = false;
        bool expired = false;

        foreach (var attempt in attempts)
        {
            ct.ThrowIfCancellationRequested();
            bool contactDelivery=!attempt.IsSibling;
            long expiry = checked(attempt.CreatedAtUnixSeconds + EnvelopeTtlSeconds);
            int count = attempt.AttemptCount;

            if (nowUnixSeconds >= expiry)
            {
                await writerGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (attempt.Status == "Uncertain")
                    {
                        uncertain |= contactDelivery;
                        vault.UpdateOutboxAndDeliveryState(attempt.AttemptId, attempt.EventId, "ExpiredUncertain", MessageDeliveryState.Uncertain, count, expiry);
                    }
                    else
                    {
                        expired |= contactDelivery;
                        vault.UpdateOutboxAndDeliveryState(attempt.AttemptId, attempt.EventId, "Expired", MessageDeliveryState.Expired, count, expiry);
                    }
                }
                finally { writerGate.Release(); }
                continue;
            }

            // A crash after this commit cannot be distinguished from a lost acknowledgement.
            count++;
            long retryAt = Math.Min(expiry, nowUnixSeconds + ComputeBackoffSeconds(count));
            RelayPutResult result;
            await writerGate.WaitAsync(ct).ConfigureAwait(false);
            byte[]? writeCapability = null;
            StoredAccountState? account = null;
            try
            {
                account = vault.LoadAccountState();
                var contact = vault.FindContact(peerChain.AccountId);
                if (account is null || contact?.Trust is not (FriendTrustState.Verified or FriendTrustState.Pinned) ||
                    !contact.RecoveryPublicKey.AsSpan().SequenceEqual(peerChain.RootIdentityMaterial) ||
                    !MatchesDirectChat(account, ownChain, peerChain, peerChain.AccountId, attempt.GroupId) ||
                    !ownProof.IsCurrentFor(ownChain, nowUnixSeconds) || !peerProof.IsCurrentFor(peerChain, nowUnixSeconds) ||
                    ownProof.WitnessTimestamp < account.HighWaterWitnessTimestamp ||
                    !MatchesDurablePeerAuthority(vault, peerChain, peerProof) ||
                    !(attempt.IsSibling?ownChain:peerChain).ActiveDevices.Any(d => d.DeviceId.AsSpan().SequenceEqual(attempt.TargetDeviceId)) ||
                    attempt.TargetDeviceId.AsSpan().SequenceEqual(account.OwnDeviceId))
                {
                    anyPending |= contactDelivery;
                    continue;
                }
                using var currentSession = vault.LoadMlsGroupSession(attempt.GroupId);
                if (currentSession is null || vault.HasPendingGroupAdvance(attempt.GroupId) || !ValidateGroupMembershipAgainstRosters(currentSession, ownChain, peerChain, out _))
                {
                    anyPending |= contactDelivery;
                    continue;
                }
                // Never release an old epoch's ciphertext after membership has changed.
                // A retry of a previously released envelope remains uncertain, not recalled.
                if (!PrivateMessage.TryPeekGroupId(attempt.SealedBytes, out var sealedGroup, out ulong sealedEpoch) ||
                    !sealedGroup.AsSpan().SequenceEqual(attempt.GroupId) ||
                    sealedEpoch != currentSession.GroupContext.Epoch)
                {
                    bool previouslyUncertain = attempt.Status == "Uncertain";
                    uncertain |= contactDelivery&&previouslyUncertain;
                    expired |= contactDelivery&&!previouslyUncertain;
                    vault.UpdateOutboxAndDeliveryState(attempt.AttemptId, attempt.EventId,
                        previouslyUncertain ? "ExpiredUncertain" : "Expired",
                        previouslyUncertain ? MessageDeliveryState.Uncertain : MessageDeliveryState.Expired,
                        attempt.AttemptCount, nowUnixSeconds);
                    continue;
                }
                writeCapability = attempt.IsSibling ? vault.ReadSiblingCapability(attempt.TargetDeviceId,ownChain.RecoveryGeneration) :
                    vault.ReadPeerMailboxCapability(peerChain.AccountId, attempt.TargetDeviceId, peerChain.RecoveryGeneration);
                if (writeCapability is null)
                {
                    anyPending |= contactDelivery;
                    bool wasUncertain=attempt.Status=="Uncertain";
                    uncertain |= contactDelivery&&wasUncertain;
                    vault.UpdateOutboxAndDeliveryState(attempt.AttemptId,attempt.EventId,wasUncertain?"Uncertain":"WaitingProof",
                        wasUncertain?MessageDeliveryState.Uncertain:MessageDeliveryState.WaitingProof,attempt.AttemptCount,Math.Min(expiry,nowUnixSeconds+30));
                    continue;
                }
                if (!vault.TryMarkAttemptDispatching(attempt.AttemptId, attempt.EventId, count, retryAt)) continue;
                result = await (attempt.IsSibling ? transport.PutSiblingInboxAsync(attempt.TargetDeviceId,writeCapability,attempt.DeliveryId,
                    attempt.SealedBytes,attempt.PayloadDigest,expiry,ct) : transport.PutInboxAsync(attempt.TargetDeviceId, writeCapability, attempt.DeliveryId,
                    attempt.SealedBytes, attempt.PayloadDigest, expiry, ct)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException ||
                (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                uncertain |= contactDelivery;
                continue;
            }
            finally
            {
                ClearAccountSecrets(account);
                if (writeCapability is not null) CryptographicOperations.ZeroMemory(writeCapability);
                writerGate.Release();
            }

            await writerGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (result.Accepted)
                {
                    anyAccepted |= contactDelivery;
                    vault.UpdateOutboxAndDeliveryState(attempt.AttemptId, attempt.EventId, "Accepted", MessageDeliveryState.Sent, count, nowUnixSeconds);
                }
                else if (result.IsConflict)
                {
                    conflict |= contactDelivery;
                    vault.UpdateOutboxAndDeliveryState(attempt.AttemptId, attempt.EventId, "Conflict", MessageDeliveryState.Failed, count, nowUnixSeconds);
                }
                else if (result.IsPermanentFailure)
                {
                    // The service rejected these exact bytes permanently (bad
                    // capability, revoked device, ...). Retrying cannot succeed;
                    // keep the server code on the attempt status so the failure
                    // says which rejection it was.
                    conflict |= contactDelivery;
                    vault.UpdateOutboxAndDeliveryState(attempt.AttemptId, attempt.EventId,
                        result.FailureCode is null ? "Rejected" : "Rejected:" + result.FailureCode,
                        MessageDeliveryState.Failed, count, nowUnixSeconds);
                }
                else
                {
                    anyPending |= contactDelivery;
                    retryAt = ApplyRetryAfter(retryAt, expiry, nowUnixSeconds, result.RetryAfterSeconds);
                    if (attempt.Status == "Uncertain")
                    {
                        uncertain |= contactDelivery;
                        vault.UpdateOutboxAndDeliveryState(attempt.AttemptId, attempt.EventId, "Uncertain", MessageDeliveryState.Uncertain, count, retryAt);
                    }
                    else
                    {
                        vault.UpdateOutboxAndDeliveryState(attempt.AttemptId, attempt.EventId, "Sealed", MessageDeliveryState.Queued, count, retryAt);
                    }
                }
            }
            finally { writerGate.Release(); }
        }

        if (uncertain) return MessageDeliveryState.Uncertain;
        if (conflict) return MessageDeliveryState.Failed;
        if (expired) return MessageDeliveryState.Expired;
        if (anyAccepted && !anyPending) return MessageDeliveryState.Sent;
        if (anyAccepted) return MessageDeliveryState.Sending;
        return MessageDeliveryState.Queued;
    }

    // Each sealed message uses up one step of this device's key chain in the group. A device
    // that is left out counts the step as missing, and after 128 in a row it can't read on.
    public async Task<bool> SendEphemeralEventAsync(
        byte[] groupId,
        byte[] peerAccountId,
        ControlChainState ownChain,
        ControlChainState peerChain,
        FreshnessDecision ownProof,
        FreshnessDecision peerProof,
        ApplicationEventKind kind,
        byte[]? binaryPayload,
        long nowUnixSeconds,
        CancellationToken ct = default,
        long? profileRevision = null)
    {
        if (kind is not (ApplicationEventKind.TypingIndicator or ApplicationEventKind.PresencePing
                or ApplicationEventKind.ProfileUpdate or ApplicationEventKind.GroupMeta or ApplicationEventKind.GroupMessage
                or ApplicationEventKind.GroupTypingIndicator))
            throw new ArgumentException("Only ephemeral/meta event kinds are supported.", nameof(kind));
        GroupTypingSignal? groupTyping = null;
        if (kind == ApplicationEventKind.GroupTypingIndicator)
        {
            if (!GroupTypingSignal.TryDecode(binaryPayload, out var scope))
                throw new InvalidDataException("Invalid group typing scope.");
            groupTyping = scope;
        }
        long? typingExpiry = groupTyping is null ? null : nowUnixSeconds + GroupTypingSignal.LifetimeSeconds;

        List<StoredOutboxAttempt> attempts;
        await writerGate.WaitAsync(ct).ConfigureAwait(false);
        StoredAccountState? account = null;
        try
        {
            if (profileRevision is long revision && vault.ReadLocalProfileRevision() != revision) return false;
            account = vault.LoadAccountState();
            var contact = vault.FindContact(peerAccountId);
            if (account is null || contact?.Trust is not (FriendTrustState.Verified or FriendTrustState.Pinned) ||
                !MatchesDirectChat(account, ownChain, peerChain, peerAccountId, groupId) ||
                !ownProof.IsCurrentFor(ownChain, nowUnixSeconds) || !peerProof.IsCurrentFor(peerChain, nowUnixSeconds) ||
                ownProof.WitnessTimestamp < account.HighWaterWitnessTimestamp ||
                !MatchesDurablePeerAuthority(vault, peerChain, peerProof))
                return false;

            var loaded = vault.LoadMlsGroupSessionWithDigest(groupId);
            using var session = loaded?.Session;
            var token = loaded?.Token;
            if (session is null || token is null || vault.HasPendingGroupAdvance(groupId) ||
                vault.HasBlockingHandshakeGap(groupId, session.GroupContext.Epoch) ||
                session.IsOwnApplicationSenderExhausted ||
                !ValidateGroupMembershipAgainstRosters(session, ownChain, peerChain, out _))
                return false;
            if (groupTyping is { } typing && (DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= typingExpiry ||
                !vault.CanUseGroupTyping(typing, ownChain.AccountId, peerAccountId)))
                return false;

            string eventId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var appEvent = new AuthenticatedAppEvent(
                eventId, groupId, ownChain.AccountId, account.OwnDeviceId, nowUnixSeconds,
                kind, "", null, nowUnixSeconds, typingExpiry, binaryPayload);
            byte[] encoded = appEvent.Encode();
            byte[] sealedBytes;
            try { sealedBytes = session.SealBucketedApplicationMessage(encoded); }
            finally { CryptographicOperations.ZeroMemory(encoded); }

            attempts = AddressToEveryDevice(ownChain, peerChain, account.OwnDeviceId, eventId, groupId,
                sealedBytes, SHA384.HashData(sealedBytes), nowUnixSeconds);

            Func<SqliteConnection, SqliteTransaction, bool>? authorize = groupTyping is { } current
                ? (conn, tx) => EncryptedVault.CanUseGroupTyping(conn, tx, current, ownChain.AccountId, peerAccountId)
                : null;
            if (!vault.SaveEphemeralMlsSession(session, nowUnixSeconds,
                Math.Max(ownProof.WitnessTimestamp, peerProof.WitnessTimestamp), token, authorize)) return false;
        }
        finally
        {
            if (account is not null) ClearAccountSecrets(account);
            writerGate.Release();
        }

        int acceptedPeers = 0;
        foreach (var attempt in attempts)
        {
            if (profileRevision is long revision)
            {
                ct.ThrowIfCancellationRequested();
                if (vault.ReadLocalProfileRevision() != revision) return false;
            }
            if (groupTyping is not null) ct.ThrowIfCancellationRequested();
            if (groupTyping is { } typing && (DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= typingExpiry ||
                !vault.CanUseGroupTyping(typing, ownChain.AccountId, peerAccountId))) break;
            byte[]? cap = attempt.IsSibling
                ? vault.ReadSiblingCapability(attempt.TargetDeviceId, ownChain.RecoveryGeneration)
                : vault.ReadPeerMailboxCapability(peerChain.AccountId, attempt.TargetDeviceId, peerChain.RecoveryGeneration);
            if (cap is null) continue;
            try
            {
                long ttl = kind switch
                {
                    ApplicationEventKind.TypingIndicator => 30,
                    ApplicationEventKind.PresencePing => 180,
                    _ => EnvelopeTtlSeconds
                };
                long expiry = typingExpiry ?? nowUnixSeconds + ttl;
                var put = attempt.IsSibling
                    ? await transport.PutSiblingInboxAsync(attempt.TargetDeviceId, cap, attempt.DeliveryId,
                        attempt.SealedBytes, attempt.PayloadDigest, expiry, ct).ConfigureAwait(false)
                    : await transport.PutInboxAsync(attempt.TargetDeviceId, cap, attempt.DeliveryId,
                        attempt.SealedBytes, attempt.PayloadDigest, expiry, ct).ConfigureAwait(false);
                if (!attempt.IsSibling && put.Accepted) acceptedPeers++;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException) { }
            finally { CryptographicOperations.ZeroMemory(cap); }
        }
        return acceptedPeers > 0 && (kind is not (ApplicationEventKind.GroupMeta or ApplicationEventKind.GroupMessage or ApplicationEventKind.ProfileUpdate) ||
            acceptedPeers == attempts.Count(attempt => !attempt.IsSibling));
    }

    private static List<StoredOutboxAttempt> SealReceipt(MlsGroupSession session, ControlChainState ownChain,
        ControlChainState peerChain, byte[] ownDeviceId, string receiptId, string targetEventId, long nowUnixSeconds)
    {
        byte[] groupId = session.GroupContext.GroupId;
        var receipt = new AuthenticatedAppEvent(receiptId, groupId, ownChain.AccountId, ownDeviceId, nowUnixSeconds,
            ApplicationEventKind.DeliveryReceipt, "", targetEventId, nowUnixSeconds, null, null);
        byte[] encoded = receipt.Encode();
        byte[] sealedBytes;
        try { sealedBytes = session.SealBucketedApplicationMessage(encoded); }
        finally { CryptographicOperations.ZeroMemory(encoded); }
        return AddressToEveryDevice(ownChain, peerChain, ownDeviceId, receiptId, groupId, sealedBytes,
            SHA384.HashData(sealedBytes), nowUnixSeconds);
    }

    private static List<StoredOutboxAttempt> AddressToEveryDevice(ControlChainState ownChain, ControlChainState peerChain,
        byte[] ownDeviceId, string eventId, byte[] groupId, byte[] sealedBytes, byte[] digest, long nowUnixSeconds)
    {
        var attempts = new List<StoredOutboxAttempt>();
        foreach (var device in peerChain.ActiveDevices) Add(device.DeviceId, sibling: false);
        foreach (var device in ownChain.ActiveDevices)
            if (!device.DeviceId.AsSpan().SequenceEqual(ownDeviceId)) Add(device.DeviceId, sibling: true);
        return attempts;

        void Add(byte[] deviceId, bool sibling) => attempts.Add(new StoredOutboxAttempt(
            Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), eventId, groupId, deviceId,
            RandomNumberGenerator.GetBytes(16), sealedBytes, digest, AttemptCount: 0, NextRetryUnixSeconds: nowUnixSeconds,
            Status: "Sealed", CreatedAtUnixSeconds: nowUnixSeconds, IsSibling: sibling));
    }

    // Retry-After is a floor, not a replacement. A full mailbox answers 60 seconds,
    // and dropping the backoff there would retry every minute for seven days.
    internal static long ApplyRetryAfter(long backoffRetryAt, long expiry, long nowUnixSeconds, long? retryAfterSeconds) =>
        retryAfterSeconds is long delay
            ? Math.Min(expiry, Math.Max(backoffRetryAt, nowUnixSeconds + Math.Clamp(delay, 1, EnvelopeTtlSeconds)))
            : backoffRetryAt;

    public static long ComputeBackoffSeconds(int attempt)
    {
        int exp = Math.Min(attempt, 8);
        int maxSec = Math.Min(300, 1 << exp);
        return RandomNumberGenerator.GetInt32(1, maxSec + 1);
    }
}
