using System.Security.Cryptography;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Mls;
using Yinwyr.Core.Storage;

namespace Yinwyr.Core.Messaging;

public sealed record SendOutcome(string EventId, MessageDeliveryState State, string? ErrorMessage = null);

public sealed record RevocationProgress(int CompletedGroups, int TotalGroups, IReadOnlyList<string> PendingGroupHexIds);

public sealed class MessagingEngine
{
    public const int HealingEventCadence = 100;
    public const long HealingTimeCadenceSeconds = 24 * 3600;
    public const long DormantLeafLimitSeconds = 7 * 24 * 3600;
    public const long EnvelopeTtlSeconds = 7 * 24 * 3600;
    public const int PullBatchLimit = 32;
    public const int MaxPagesPerDrain = 16;

    private readonly EncryptedVault vault;
    private readonly IRelayTransport transport;
    private SemaphoreSlim writerGate => vault.MessagingGate;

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
        bool queueOnly = false)
    {
        if (string.IsNullOrWhiteSpace(bodyText))
            throw new ArgumentException("Message cannot be empty.", nameof(bodyText));

        return await EnqueueAppEventAsync(
            chatId, groupId, peerAccountId, ownChain, peerChain, ownProof, peerProof,
            ApplicationEventKind.TextMessage, bodyText, replyToEventId, nowUnixSeconds, ct, queueOnly).ConfigureAwait(false);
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
        bool queueOnly = false)
    {
        if (string.IsNullOrWhiteSpace(targetEventId) || string.IsNullOrWhiteSpace(newBodyText))
            throw new ArgumentException("Target event and body are required.");

        return EnqueueAppEventAsync(
            chatId, groupId, peerAccountId, ownChain, peerChain, ownProof, peerProof,
            ApplicationEventKind.EditMessage, newBodyText, targetEventId, nowUnixSeconds, ct, queueOnly);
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
        bool queueOnly)
    {
        List<StoredOutboxAttempt> attempts;
        string eventId;

        await writerGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account not initialized.");
            if (account.IsRetired || account.IsFrozenEquivocation || ownChain.IsRetired || ownChain.IsFrozenEquivocation)
                return new SendOutcome("", MessageDeliveryState.Failed, "Account is frozen or retired.");

            var contact = vault.FindContact(peerAccountId);
            if (contact is null)
                return new SendOutcome("", MessageDeliveryState.Failed, "Unknown contact.");
            if (contact.Trust == FriendTrustState.Blocked)
                return new SendOutcome("", MessageDeliveryState.Failed, "Contact is blocked.");
            if (contact.Trust != FriendTrustState.Verified)
                return new SendOutcome("", MessageDeliveryState.WaitingProof, "Contact must be verified before sending.");
            if (!contact.RecoveryPublicKey.AsSpan().SequenceEqual(peerChain.RecoveryPublicKey))
                return new SendOutcome("", MessageDeliveryState.Failed, "Contact identity root changed; re-verification required.");
            foreach (var device in peerChain.ActiveDevices)
            {
                byte[]? cap = vault.ReadPeerMailboxCapability(peerAccountId, device.DeviceId, peerChain.RecoveryGeneration);
                if (cap is null)
                    return new SendOutcome("", MessageDeliveryState.WaitingProof, "Missing verified device mailbox grant.");
                CryptographicOperations.ZeroMemory(cap);
            }

            if (!MatchesDirectChat(account, ownChain, peerChain, peerAccountId, groupId) ||
                !ownProof.IsCurrentFor(ownChain, nowUnixSeconds) || !peerProof.IsCurrentFor(peerChain, nowUnixSeconds))
                return new SendOutcome("", MessageDeliveryState.WaitingProof, "Current account and contact proofs required.");

            using var session = vault.LoadMlsGroupSession(groupId);
            if (session is null)
                return new SendOutcome("", MessageDeliveryState.Failed, "MLS session missing for conversation.");

            if (vault.HasPendingGroupAdvance(groupId))
                return new SendOutcome("",MessageDeliveryState.WaitingProof,"Ordered group transition is pending.");
            if (!ValidateGroupMembershipAgainstRosters(session, ownChain, peerChain, out string? rosterError))
                return new SendOutcome("", MessageDeliveryState.WaitingProof, rosterError);

            eventId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            long logicalSeq = nowUnixSeconds;

            var appEvent = new AuthenticatedAppEvent(
                eventId,
                groupId,
                account.AccountId,
                account.OwnDeviceId,
                logicalSeq,
                kind,
                bodyText,
                targetEventId,
                nowUnixSeconds,
                ExpiresAtUnixSeconds: null,
                BinaryPayload: null);

            byte[] sealedBytes = session.SealBucketedApplicationMessage(appEvent.Encode());
            byte[] payloadDigest = SHA384.HashData(sealedBytes);

            attempts = new List<StoredOutboxAttempt>();
            foreach (var target in peerChain.ActiveDevices.Select(d=>(Device:d,Sibling:false))
                .Concat(ownChain.ActiveDevices.Where(d=>!d.DeviceId.AsSpan().SequenceEqual(account.OwnDeviceId))
                    .Select(d=>(Device:d,Sibling:true))))
            {
                byte[] deliveryId = RandomNumberGenerator.GetBytes(16);
                string attemptId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                attempts.Add(new StoredOutboxAttempt(
                    attemptId,
                    eventId,
                    groupId,
                    target.Device.DeviceId,
                    deliveryId,
                    sealedBytes,
                    payloadDigest,
                    AttemptCount: 0,
                    NextRetryUnixSeconds: nowUnixSeconds,
                    Status: "Sealed",
                    CreatedAtUnixSeconds: nowUnixSeconds,IsSibling:target.Sibling));
            }

            if (attempts.Count == 0)
                return new SendOutcome(eventId, MessageDeliveryState.WaitingProof, "No active peer devices.");

            vault.EnsureConversation(new StoredConversation(chatId, peerAccountId, groupId, false, false, false, nowUnixSeconds));
            if (kind == ApplicationEventKind.TextMessage)
            {
                var storedEvent = new StoredChatEvent(
                    eventId,
                    chatId,
                    account.AccountId,
                    account.OwnDeviceId,
                    logicalSeq,
                    "text",
                    bodyText,
                    targetEventId,
                    MessageDeliveryState.Queued,
                    nowUnixSeconds,
                    ExpiresAtUnixSeconds: null,
                    IsUnread: false,
                    IsDeletedLocal: false);
                vault.CommitSealedSend(storedEvent, attempts, session, nowUnixSeconds);
            }
            else
            {
                var hiddenControl = new StoredChatEvent(
                    eventId, chatId, account.AccountId, account.OwnDeviceId, logicalSeq,
                    "control", "", targetEventId, MessageDeliveryState.Queued, nowUnixSeconds, null, false, false);
                vault.CommitControlOutbox(chatId, hiddenControl, attempts, session, nowUnixSeconds, (conn, tx) =>
                {
                    if (kind == ApplicationEventKind.EditMessage && targetEventId is not null)
                    {
                        using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = "UPDATE events SET body_text = $b, edited_at = $ts WHERE event_id = $tid AND chat_id = $cid AND author_account_id = $aid AND is_withdrawn = 0;";
                        cmd.Parameters.AddWithValue("$b", bodyText);
                        cmd.Parameters.AddWithValue("$ts", nowUnixSeconds);
                        cmd.Parameters.AddWithValue("$tid", targetEventId);
                        cmd.Parameters.AddWithValue("$cid", chatId);
                        cmd.Parameters.AddWithValue("$aid", account.AccountId);
                        if (cmd.ExecuteNonQuery() != 1)
                            throw new InvalidOperationException("Cannot edit missing or unauthorized message.");
                    }
                    else if (kind == ApplicationEventKind.WithdrawMessage && targetEventId is not null)
                    {
                        using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = "UPDATE events SET is_withdrawn = 1, body_text = '', edited_at = $ts WHERE event_id = $tid AND chat_id = $cid AND author_account_id = $aid;";
                        cmd.Parameters.AddWithValue("$ts", nowUnixSeconds);
                        cmd.Parameters.AddWithValue("$tid", targetEventId);
                        cmd.Parameters.AddWithValue("$cid", chatId);
                        cmd.Parameters.AddWithValue("$aid", account.AccountId);
                        if (cmd.ExecuteNonQuery() != 1)
                            throw new InvalidOperationException("Cannot withdraw missing or unauthorized message.");
                    }
                    else if (kind == ApplicationEventKind.Reaction && targetEventId is not null)
                    {
                        using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        if (string.IsNullOrEmpty(bodyText))
                        {
                            cmd.CommandText = "DELETE FROM event_reactions WHERE event_id = $tid AND author_account_id = $aid;";
                        }
                        else
                        {
                            cmd.CommandText = """
                                INSERT INTO event_reactions(event_id, author_account_id, reaction_text, updated_at)
                                VALUES($tid, $aid, $react, $ts)
                                ON CONFLICT(event_id, author_account_id) DO UPDATE SET reaction_text = excluded.reaction_text, updated_at = excluded.updated_at;
                                """;
                            cmd.Parameters.AddWithValue("$react", bodyText);
                            cmd.Parameters.AddWithValue("$ts", nowUnixSeconds);
                        }
                        cmd.Parameters.AddWithValue("$tid", targetEventId);
                        cmd.Parameters.AddWithValue("$aid", account.AccountId);
                        cmd.ExecuteNonQuery();
                    }
                });
            }

        }
        finally
        {
            writerGate.Release();
        }

        if (queueOnly) return new SendOutcome(eventId, MessageDeliveryState.Queued);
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
        try
        {
            var account = vault.LoadAccountState();
            var contact = vault.FindContact(peerChain.AccountId);
            if (account is null || contact?.Trust != FriendTrustState.Verified ||
                !contact.RecoveryPublicKey.AsSpan().SequenceEqual(peerChain.RecoveryPublicKey) ||
                !ownProof.IsCurrentFor(ownChain, nowUnixSeconds) || !peerProof.IsCurrentFor(peerChain, nowUnixSeconds))
                return 0;

            var groupId = PairingCeremony.DeriveCanonicalDirectGroupId(account.AccountId, contact.AccountId,ownChain.RecoveryGeneration,peerChain.RecoveryGeneration);
            if (!MatchesDirectChat(account, ownChain, peerChain, contact.AccountId, groupId))
                return 0;

            vault.ReconcileRevokedTargets(contact.AccountId, peerChain,ownChain);

            using var session = vault.LoadMlsGroupSession(groupId);
            if (session is null || vault.HasPendingGroupAdvance(groupId) || !ValidateGroupMembershipAgainstRosters(session, ownChain, peerChain, out _))
                return 0;

            pending = vault.GetPendingOutboxAttempts(contact.AccountId, nowUnixSeconds)
                .Where(a => a.GroupId.AsSpan().SequenceEqual(groupId) &&
                    (a.IsSibling?ownChain:peerChain).ActiveDevices.Any(d => d.DeviceId.AsSpan().SequenceEqual(a.TargetDeviceId)))
                .ToArray();
        }
        finally
        {
            writerGate.Release();
        }

        if (pending.Length > 0)
            await DispatchOutboxAttemptsAsync(pending, ownChain, peerChain, ownProof, peerProof, nowUnixSeconds, ct).ConfigureAwait(false);
        return pending.Length;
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
        ReceiveInboxCoreAsync(ownChain, [new PeerMessagingContext(chatId, groupId, peerChain, peerProof)],
            ownProof, 0, false, nowUnixSeconds, ct);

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
        CancellationToken ct)
    {
        StoredAccountState account;
        long cursor;
        var peersByGroup = new Dictionary<string, PeerMessagingContext>(StringComparer.Ordinal);

        await writerGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account not initialized.");
            if (account.IsRetired || account.IsFrozenEquivocation || ownChain.IsRetired || ownChain.IsFrozenEquivocation)
                return new InboxDrainResult(0, 0, 0);

            if (!account.AccountId.AsSpan().SequenceEqual(ownChain.AccountId) ||
                !account.ControlChainHeadDigest.AsSpan().SequenceEqual(ownChain.HeadDigest) ||
                !ownChain.IsAuthorizedMlsLeaf(account.MlsSigningPublicKey, account.OwnDeviceId) ||
                !ownProof.IsCurrentFor(ownChain, nowUnixSeconds))
                return new InboxDrainResult(0, 0, 0);

            foreach (var p in peers)
            {
                var contact = vault.FindContact(p.PeerChain.AccountId);
                if (contact is null) continue;
                if (!contact.RecoveryPublicKey.AsSpan().SequenceEqual(p.PeerChain.RecoveryPublicKey)) continue;
                if (!MatchesDirectChat(account, ownChain, p.PeerChain, contact.AccountId, p.GroupId)) continue;
                if (!p.PeerProof.IsCurrentFor(p.PeerChain, nowUnixSeconds)) continue;
                peersByGroup[Convert.ToHexString(p.GroupId)] = p;
            }

            if (peersByGroup.Count == 0 && !quarantineUnknownGroups)
                return new InboxDrainResult(0, 0, 0);

            cursor = afterSequenceOverride ?? 0;
        }
        finally
        {
            writerGate.Release();
        }

        int processed = 0;
        int quarantined = 0;
        long highestContiguousAcked = cursor;
        bool sawSkippedDeferred = false;
        bool exhaustedScanBudget = false;

        for (int page = 0; page < MaxPagesPerDrain; page++)
        {
            ct.ThrowIfCancellationRequested();
            var envelopes = await transport.PullInboxAsync(account.OwnDeviceId, cursor, PullBatchLimit, ct).ConfigureAwait(false);
            if (envelopes.Count == 0) break;

            var ackIds = new List<byte[]>(envelopes.Count);

            foreach (var env in envelopes)
            {
                ct.ThrowIfCancellationRequested();
                cursor = Math.Max(cursor, env.Sequence);

                if (!SHA384.HashData(env.Ciphertext).AsSpan().SequenceEqual(env.Digest))
                {
                    await writerGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        vault.RecordQuarantinedEnvelope(env.DeliveryId, null, env.Digest, env.Sequence, "corrupt_digest", nowUnixSeconds);
                    }
                    finally { writerGate.Release(); }
                    ackIds.Add(env.DeliveryId);
                    quarantined++;
                    if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                    continue;
                }

                if (!PrivateMessage.TryPeekGroupId(env.Ciphertext, out byte[] envGroupId, out ulong envEpoch))
                {
                    await writerGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        vault.RecordQuarantinedEnvelope(env.DeliveryId, null, env.Digest, env.Sequence, "malformed_mls", nowUnixSeconds);
                    }
                    finally { writerGate.Release(); }
                    ackIds.Add(env.DeliveryId);
                    quarantined++;
                    if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                    continue;
                }

                string gidHex = Convert.ToHexString(envGroupId);

                await writerGate.WaitAsync(ct).ConfigureAwait(false);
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
                        if (quarantineUnknownGroups && vault.LoadMlsGroupSession(envGroupId) is null)
                        {
                            vault.RecordQuarantinedEnvelope(env.DeliveryId, envGroupId, env.Digest, env.Sequence, "unknown_group", nowUnixSeconds);
                            AddAckIfMissing(ackIds, env.DeliveryId);
                            quarantined++;
                            if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                        }
                        else
                        {
                            sawSkippedDeferred = true;
                        }
                        continue;
                    }

                    var currentAcct = vault.LoadAccountState();
                    var contact = vault.FindContact(peerCtx.PeerChain.AccountId);
                    if (currentAcct is null || contact is null ||
                        !ownProof.IsCurrentFor(ownChain, nowUnixSeconds) ||
                        !peerCtx.PeerProof.IsCurrentFor(peerCtx.PeerChain, nowUnixSeconds))
                    {
                        sawSkippedDeferred = true;
                        continue;
                    }

                    if (contact.Trust == FriendTrustState.Blocked)
                    {
                        vault.RecordQuarantinedEnvelope(env.DeliveryId, envGroupId, env.Digest, env.Sequence, "blocked_contact", nowUnixSeconds);
                        AddAckIfMissing(ackIds, env.DeliveryId);
                        quarantined++;
                        if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                        continue;
                    }

                    if (contact.Trust != FriendTrustState.Verified)
                    {
                        sawSkippedDeferred = true;
                        continue;
                    }

                    using var session = vault.LoadMlsGroupSession(envGroupId);
                    if (session is null)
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
                        }
                        continue;
                    }

                    if(vault.HasPendingGroupAdvance(envGroupId)||envEpoch>session.GroupContext.Epoch)
                    {
                        sawSkippedDeferred=true;
                        continue;
                    }
                    try
                    {
                        var ac = session.OpenPrivateMessage(env.Ciphertext);
                        if (ac.Content.ContentType == ContentType.Application && ac.Content.ApplicationData is not null)
                        {
                            var appEvent = AuthenticatedAppEvent.Decode(ac.Content.ApplicationData);
                            uint senderLeaf = ac.Content.Sender.LeafIndex!.Value;
                            var leaf = session.Tree.GetLeaf(checked((int)senderLeaf))!;

                            bool sibling=ownChain.IsAuthorizedMlsLeaf(leaf.SignatureKey,leaf.Credential.Identity) &&
                                !leaf.Credential.Identity.AsSpan().SequenceEqual(currentAcct.OwnDeviceId);
                            var senderChain=sibling?ownChain:peerCtx.PeerChain;
                            if (!ValidateGroupMembershipAgainstRosters(session, ownChain, peerCtx.PeerChain, out _) ||
                                !senderChain.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity) ||
                                !appEvent.AuthorAccountId.AsSpan().SequenceEqual(senderChain.AccountId) ||
                                !appEvent.AuthorDeviceId.AsSpan().SequenceEqual(leaf.Credential.Identity) ||
                                !appEvent.ConversationGroupId.AsSpan().SequenceEqual(envGroupId))
                            {
                                vault.RecordQuarantinedEnvelope(env.DeliveryId, envGroupId, env.Digest, env.Sequence, "unauthorized_sender", nowUnixSeconds);
                                AddAckIfMissing(ackIds, env.DeliveryId);
                                quarantined++;
                                if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                                continue;
                            }

                            if (appEvent.Kind == ApplicationEventKind.DeliveryReceipt && appEvent.TargetEventId is not null)
                            {
                                bool committedReceipt = vault.CommitReceipt(
                                    env.DeliveryId, env.Digest, env.Sequence,
                                    appEvent.TargetEventId, peerCtx.ChatId,
                                    appEvent.AuthorDeviceId, session, nowUnixSeconds,isSibling:sibling);
                                AddAckIfMissing(ackIds, env.DeliveryId);
                                if (committedReceipt) processed++;
                                if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                                continue;
                            }

                            if (appEvent.Kind == ApplicationEventKind.EditMessage && appEvent.TargetEventId is not null)
                            {
                                if (vault.CommitEditMessage(env.DeliveryId, env.Digest, env.Sequence, peerCtx.ChatId,
                                    appEvent.AuthorAccountId, appEvent.TargetEventId, appEvent.BodyText,
                                    appEvent.CreatedAtUnixSeconds, session, nowUnixSeconds))
                                    processed++;
                                AddAckIfMissing(ackIds, env.DeliveryId);
                                if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                                continue;
                            }

                            if (appEvent.Kind == ApplicationEventKind.WithdrawMessage && appEvent.TargetEventId is not null)
                            {
                                if (vault.CommitWithdrawMessage(env.DeliveryId, env.Digest, env.Sequence, peerCtx.ChatId,
                                    appEvent.AuthorAccountId, appEvent.TargetEventId,
                                    appEvent.CreatedAtUnixSeconds, session, nowUnixSeconds))
                                    processed++;
                                AddAckIfMissing(ackIds, env.DeliveryId);
                                if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                                continue;
                            }

                            if (appEvent.Kind == ApplicationEventKind.Reaction && appEvent.TargetEventId is not null)
                            {
                                if (vault.CommitReaction(env.DeliveryId, env.Digest, env.Sequence, peerCtx.ChatId,
                                    appEvent.AuthorAccountId, appEvent.TargetEventId, appEvent.BodyText,
                                    appEvent.CreatedAtUnixSeconds, session, nowUnixSeconds))
                                    processed++;
                                AddAckIfMissing(ackIds, env.DeliveryId);
                                if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                                continue;
                            }

                            if (appEvent.Kind != ApplicationEventKind.TextMessage || string.IsNullOrWhiteSpace(appEvent.BodyText))
                            {
                                vault.RecordQuarantinedEnvelope(env.DeliveryId, envGroupId, env.Digest, env.Sequence, "unsupported_event", nowUnixSeconds);
                                AddAckIfMissing(ackIds, env.DeliveryId);
                                quarantined++;
                                if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                                continue;
                            }

                            var stored = new StoredChatEvent(
                                appEvent.EventId,
                                peerCtx.ChatId,
                                appEvent.AuthorAccountId,
                                appEvent.AuthorDeviceId,
                                appEvent.LogicalSequence,
                                "text",
                                appEvent.BodyText,
                                appEvent.TargetEventId,
                                sibling?MessageDeliveryState.Synced:MessageDeliveryState.Delivered,
                                appEvent.CreatedAtUnixSeconds,
                                appEvent.ExpiresAtUnixSeconds,
                                IsUnread: !sibling,
                                IsDeletedLocal: false);

                            vault.EnsureConversation(new StoredConversation(peerCtx.ChatId, peerCtx.PeerChain.AccountId, envGroupId, false, false, false, nowUnixSeconds));
                            string receiptId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
                            var receipt = new AuthenticatedAppEvent(receiptId, envGroupId, currentAcct.AccountId,
                                currentAcct.OwnDeviceId, nowUnixSeconds, ApplicationEventKind.DeliveryReceipt,
                                "", appEvent.EventId, nowUnixSeconds, null, null);
                            byte[] bytes = session.SealBucketedApplicationMessage(receipt.Encode());
                            var attempt = new StoredOutboxAttempt(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
                                receiptId, envGroupId, appEvent.AuthorDeviceId, RandomNumberGenerator.GetBytes(16),
                                bytes, SHA384.HashData(bytes), 0, nowUnixSeconds, "Sealed", nowUnixSeconds,IsSibling:sibling);
                            var hidden = new StoredChatEvent(receiptId, peerCtx.ChatId, currentAcct.AccountId, currentAcct.OwnDeviceId,
                                nowUnixSeconds, "receipt", "", appEvent.EventId, MessageDeliveryState.Queued,
                                nowUnixSeconds, null, false, false);

                            var res = vault.CommitReceivedEvent(env.DeliveryId, env.Digest, env.Sequence, hidden, attempt, stored, session, nowUnixSeconds);
                            AddAckIfMissing(ackIds, env.DeliveryId);
                            if (res == ReceivedCommitResult.Committed) processed++;
                            else if (res is ReceivedCommitResult.Conflict) quarantined++;
                            if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                        }
                        else
                        {
                            // Handshake messages advance only through the ordered epoch path.
                            vault.RecordQuarantinedEnvelope(env.DeliveryId,envGroupId,env.Digest,env.Sequence,
                                "unordered_handshake",nowUnixSeconds);
                            AddAckIfMissing(ackIds,env.DeliveryId);
                            quarantined++;
                            if(!sawSkippedDeferred)highestContiguousAcked=Math.Max(highestContiguousAcked,env.Sequence);
                        }
                    }
                    catch (Exception ex) when (ex is CryptographicException or InvalidDataException)
                    {
                        vault.RecordQuarantinedEnvelope(env.DeliveryId, envGroupId, env.Digest, env.Sequence, "unreadable_mls", nowUnixSeconds);
                        AddAckIfMissing(ackIds, env.DeliveryId);
                        quarantined++;
                        if (!sawSkippedDeferred) highestContiguousAcked = Math.Max(highestContiguousAcked, env.Sequence);
                    }
                }
                finally
                {
                    writerGate.Release();
                }
            }

            if (ackIds.Count > 0)
            {
                await transport.AckInboxAsync(account.OwnDeviceId, ackIds, ct).ConfigureAwait(false);
                if (highestContiguousAcked > 0)
                {
                    await writerGate.WaitAsync(ct).ConfigureAwait(false);
                    try { vault.AdvanceInboxCursor(account.OwnDeviceId, highestContiguousAcked); }
                    finally { writerGate.Release(); }
                }
            }

            // A byte-limited relay page can be short even with more queued items.
            // Only an empty page proves that this bounded scan reached its end.
            exhaustedScanBudget = page == MaxPagesPerDrain - 1;
        }

        return new InboxDrainResult(processed, quarantined, highestContiguousAcked, exhaustedScanBudget);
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
        out string? errorReason)
    {
        errorReason = null;
        var expectedDevices = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in ownChain.ActiveDevices)
            expectedDevices.Add(Convert.ToHexString(d.DeviceId));
        foreach (var d in peerChain.ActiveDevices)
            expectedDevices.Add(Convert.ToHexString(d.DeviceId));

        var actualDevices = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < session.Tree.LeafCount; i++)
        {
            var leaf = session.Tree.GetLeaf(i);
            if (leaf is null) continue;

            bool authorized = ownChain.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity) ||
                              peerChain.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity);
            if (!authorized)
            {
                errorReason = "Group contains an unauthorized or revoked device leaf; removal Commit required before sending.";
                return false;
            }
            if (!actualDevices.Add(Convert.ToHexString(leaf.Credential.Identity)))
            {
                errorReason = "Duplicate device leaf.";
                return false;
            }
        }

        if (expectedDevices.Count != ownChain.ActiveDevices.Count + peerChain.ActiveDevices.Count ||
            !actualDevices.SetEquals(expectedDevices))
        {
            errorReason = "Group membership does not yet include all active authorized devices.";
            return false;
        }

        return true;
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
            try
            {
                var account = vault.LoadAccountState();
                var contact = vault.FindContact(peerChain.AccountId);
                if (account is null || contact?.Trust != FriendTrustState.Verified ||
                    !contact.RecoveryPublicKey.AsSpan().SequenceEqual(peerChain.RecoveryPublicKey) ||
                    !MatchesDirectChat(account, ownChain, peerChain, peerChain.AccountId, attempt.GroupId) ||
                    !ownProof.IsCurrentFor(ownChain, nowUnixSeconds) || !peerProof.IsCurrentFor(peerChain, nowUnixSeconds) ||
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
                else
                {
                    anyPending |= contactDelivery;
                    if (result.RetryAfterSeconds is long delay)
                        retryAt = Math.Min(expiry, nowUnixSeconds + Math.Clamp(delay, 1, EnvelopeTtlSeconds));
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

    public static long ComputeBackoffSeconds(int attempt)
    {
        int exp = Math.Min(attempt, 8);
        int maxSec = Math.Min(300, 1 << exp);
        return RandomNumberGenerator.GetInt32(1, maxSec + 1);
    }
}