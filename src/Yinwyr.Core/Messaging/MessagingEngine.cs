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
            if (contact.InboxWriteCapability is null || contact.InboxWriteCapability.Length != 32)
                return new SendOutcome("", MessageDeliveryState.Failed, "Missing peer write capability.");

            if (!MatchesDirectChat(account, ownChain, peerChain, peerAccountId, groupId) ||
                !ownProof.IsCurrentFor(ownChain, nowUnixSeconds) || !peerProof.IsCurrentFor(peerChain, nowUnixSeconds))
                return new SendOutcome("", MessageDeliveryState.WaitingProof, "Current account and contact proofs required.");

            using var session = vault.LoadMlsGroupSession(groupId);
            if (session is null)
                return new SendOutcome("", MessageDeliveryState.Failed, "MLS session missing for conversation.");

            if (!ValidateGroupMembershipAgainstRosters(session, ownChain, peerChain, out string? rosterError))
                return new SendOutcome("", MessageDeliveryState.WaitingProof, rosterError);

            string eventId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            long logicalSeq = nowUnixSeconds;

            var appEvent = new AuthenticatedAppEvent(
                eventId,
                groupId,
                account.AccountId,
                account.OwnDeviceId,
                logicalSeq,
                ApplicationEventKind.TextMessage,
                bodyText,
                replyToEventId,
                nowUnixSeconds,
                ExpiresAtUnixSeconds: null,
                BinaryPayload: null);

            byte[] sealedBytes = session.SealBucketedApplicationMessage(appEvent.Encode());
            byte[] payloadDigest = SHA384.HashData(sealedBytes);

            // Fan-out to peer active devices (using peer's inbox capability).
            // In YINWYR, each device has its own mailbox; for direct delivery we target each active peer device.
            var attempts = new List<StoredOutboxAttempt>();
            foreach (var peerDev in peerChain.ActiveDevices)
            {
                byte[] deliveryId = RandomNumberGenerator.GetBytes(16);
                string attemptId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                attempts.Add(new StoredOutboxAttempt(
                    attemptId,
                    eventId,
                    groupId,
                    peerDev.DeviceId,
                    deliveryId,
                    sealedBytes,
                    payloadDigest,
                    AttemptCount: 0,
                    NextRetryUnixSeconds: nowUnixSeconds,
                    Status: "Sealed",
                    CreatedAtUnixSeconds: nowUnixSeconds));
            }

            if (attempts.Count == 0)
                return new SendOutcome(eventId, MessageDeliveryState.WaitingProof, "No active peer devices.");

            var storedEvent = new StoredChatEvent(
                eventId,
                chatId,
                account.AccountId,
                account.OwnDeviceId,
                logicalSeq,
                "text",
                bodyText,
                replyToEventId,
                MessageDeliveryState.Queued,
                nowUnixSeconds,
                ExpiresAtUnixSeconds: null,
                IsUnread: false,
                IsDeletedLocal: false);

            vault.EnsureConversation(new StoredConversation(chatId, peerAccountId, groupId, false, false, false, nowUnixSeconds));
            vault.CommitSealedSend(storedEvent, attempts, session, nowUnixSeconds);

            if (queueOnly) return new SendOutcome(eventId, MessageDeliveryState.Queued);
            var finalState = await DispatchOutboxAttemptsAsync(attempts, contact.InboxWriteCapability, nowUnixSeconds, ct).ConfigureAwait(false);
            return new SendOutcome(eventId, finalState);
        }
        finally
        {
            writerGate.Release();
        }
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
        groupId.AsSpan().SequenceEqual(PairingCeremony.DeriveCanonicalDirectGroupId(account.AccountId, peerId));

    public async Task<int> RetryPendingOutboxAsync(
        ControlChainState ownChain,
        ControlChainState peerChain,
        FreshnessDecision ownProof,
        FreshnessDecision peerProof,
        long nowUnixSeconds,
        CancellationToken ct = default)
    {
        await writerGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var account = vault.LoadAccountState();
            var contact = vault.FindContact(peerChain.AccountId);
            if (account is null || contact?.Trust != FriendTrustState.Verified ||
                contact.InboxWriteCapability is not { Length: 32 } ||
                !contact.RecoveryPublicKey.AsSpan().SequenceEqual(peerChain.RecoveryPublicKey) ||
                !ownProof.IsCurrentFor(ownChain, nowUnixSeconds) || !peerProof.IsCurrentFor(peerChain, nowUnixSeconds))
                return 0;

            var groupId = PairingCeremony.DeriveCanonicalDirectGroupId(account.AccountId, contact.AccountId);
            if (!MatchesDirectChat(account, ownChain, peerChain, contact.AccountId, groupId))
                return 0;

            using var session = vault.LoadMlsGroupSession(groupId);
            if (session is null || !ValidateGroupMembershipAgainstRosters(session, ownChain, peerChain, out _))
                return 0;

            var pending = vault.GetPendingOutboxAttempts(contact.AccountId, nowUnixSeconds)
                .Where(a => a.GroupId.AsSpan().SequenceEqual(groupId) &&
                    peerChain.ActiveDevices.Any(d => d.DeviceId.AsSpan().SequenceEqual(a.TargetDeviceId)))
                .ToArray();
            if (pending.Length > 0)
                await DispatchOutboxAttemptsAsync(pending, contact.InboxWriteCapability, nowUnixSeconds, ct).ConfigureAwait(false);
            return pending.Length;
        }
        finally
        {
            writerGate.Release();
        }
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
        await writerGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account not initialized.");
            var contact = vault.FindContact(peerChain.AccountId);
            if (contact?.Trust != FriendTrustState.Verified ||
                !contact.RecoveryPublicKey.AsSpan().SequenceEqual(peerChain.RecoveryPublicKey) ||
                !MatchesDirectChat(account, ownChain, peerChain, contact.AccountId, groupId) ||
                !ownProof.IsCurrentFor(ownChain, nowUnixSeconds) || !peerProof.IsCurrentFor(peerChain, nowUnixSeconds))
                return 0;

            var envelopes = await transport.PullInboxAsync(account.OwnDeviceId, afterSequence, PullBatchLimit, ct).ConfigureAwait(false);
            if (envelopes.Count == 0)
                return 0;

            var ackIds = new List<byte[]>(envelopes.Count);
            int processed = 0;

            foreach (var env in envelopes)
            {
                if (!SHA384.HashData(env.Ciphertext).AsSpan().SequenceEqual(env.Digest))
                    continue; // Corrupt envelope quarantined, not ACKed as processed

                if (vault.AlreadyReceived(env.DeliveryId, groupId, env.Digest))
                {
                    if (!ackIds.Any(id => id.AsSpan().SequenceEqual(env.DeliveryId)))
                        ackIds.Add(env.DeliveryId);
                    continue;
                }

                // Each envelope starts at the last committed ratchet, including after an epoch transition.
                using var session = vault.LoadMlsGroupSession(groupId);
                if (session is null) break;
                try
                {
                    var ac = session.OpenPrivateMessage(env.Ciphertext);
                    if (ac.Content.ContentType == ContentType.Application && ac.Content.ApplicationData is not null)
                    {
                        var appEvent = AuthenticatedAppEvent.Decode(ac.Content.ApplicationData);
                        uint senderLeaf = ac.Content.Sender.LeafIndex!.Value;
                        var leaf = session.Tree.GetLeaf(checked((int)senderLeaf))!;

                        if (!ValidateGroupMembershipAgainstRosters(session, ownChain, peerChain, out _) ||
                            !peerChain.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity) ||
                            !appEvent.AuthorAccountId.AsSpan().SequenceEqual(peerChain.AccountId) ||
                            !appEvent.AuthorDeviceId.AsSpan().SequenceEqual(leaf.Credential.Identity) ||
                            !appEvent.ConversationGroupId.AsSpan().SequenceEqual(groupId))
                            continue;

                        if (appEvent.Kind == ApplicationEventKind.DeliveryReceipt && appEvent.TargetEventId is not null)
                        {
                            if (vault.CommitReceipt(env.DeliveryId, env.Digest, appEvent.TargetEventId, chatId,
                                appEvent.AuthorDeviceId, session, nowUnixSeconds))
                            {
                                ackIds.Add(env.DeliveryId);
                                processed++;
                            }
                            continue;
                        }

                        if (appEvent.Kind != ApplicationEventKind.TextMessage || string.IsNullOrWhiteSpace(appEvent.BodyText))
                            continue;

                        var stored = new StoredChatEvent(
                            appEvent.EventId,
                            chatId,
                            appEvent.AuthorAccountId,
                            appEvent.AuthorDeviceId,
                            appEvent.LogicalSequence,
                            appEvent.Kind == ApplicationEventKind.TextMessage ? "text" : appEvent.Kind.ToString(),
                            appEvent.BodyText,
                            appEvent.TargetEventId,
                            MessageDeliveryState.Delivered,
                            appEvent.CreatedAtUnixSeconds,
                            appEvent.ExpiresAtUnixSeconds,
                            IsUnread: true,
                            IsDeletedLocal: false);

                        vault.EnsureConversation(new StoredConversation(chatId, appEvent.AuthorAccountId, groupId, false, false, false, nowUnixSeconds));
                        string receiptId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
                        var receipt = new AuthenticatedAppEvent(receiptId, groupId, account.AccountId,
                            account.OwnDeviceId, nowUnixSeconds, ApplicationEventKind.DeliveryReceipt,
                            "", appEvent.EventId, nowUnixSeconds, null, null);
                        byte[] bytes = session.SealBucketedApplicationMessage(receipt.Encode());
                        var attempt = new StoredOutboxAttempt(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
                            receiptId, groupId, appEvent.AuthorDeviceId, RandomNumberGenerator.GetBytes(16),
                            bytes, SHA384.HashData(bytes), 0, nowUnixSeconds, "Sealed", nowUnixSeconds);
                        var hidden = new StoredChatEvent(receiptId, chatId, account.AccountId, account.OwnDeviceId,
                            nowUnixSeconds, "receipt", "", appEvent.EventId, MessageDeliveryState.Queued,
                            nowUnixSeconds, null, false, false);
                        if (vault.CommitReceivedEvent(env.DeliveryId, env.Digest, hidden, attempt, stored, session, nowUnixSeconds))
                        {
                            ackIds.Add(env.DeliveryId);
                            processed++;
                        }
                    }
                    else if (ac.Content.ContentType == ContentType.Commit)
                    {
                        using var nextSession = session.ProcessCommit(
                            ac,
                            nowUnixSeconds: (ulong)nowUnixSeconds,
                            rosterValidator: (leaf, _) =>
                                ownChain.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity) ||
                                peerChain.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity));
                        vault.SaveMlsGroupSession(nextSession, nowUnixSeconds, resetUpdateCounter: true);
                        ackIds.Add(env.DeliveryId);
                        processed++;
                    }
                }
                catch (CryptographicException)
                {
                    // Replay or invalid ciphertext: do not advance state; ignore duplicate or malformed item safely.
                }
                catch (InvalidDataException)
                {
                    // Invalid MLS frame or tampered signature: fail closed without state mutation.
                }
            }

            if (ackIds.Count > 0)
                await transport.AckInboxAsync(account.OwnDeviceId, ackIds, ct).ConfigureAwait(false);

            return processed;
        }
        finally
        {
            writerGate.Release();
        }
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
        byte[] writeCapability,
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
            long expiry = checked(attempt.CreatedAtUnixSeconds + EnvelopeTtlSeconds);
            int count = attempt.AttemptCount;
            void Record(string status, MessageDeliveryState state, long due) =>
                vault.UpdateOutboxAndDeliveryState(attempt.AttemptId, attempt.EventId, status, state, count, due);

            if (nowUnixSeconds >= expiry)
            {
                if (attempt.Status == "Uncertain")
                {
                    uncertain = true;
                    Record("ExpiredUncertain", MessageDeliveryState.Uncertain, expiry);
                }
                else
                {
                    expired = true;
                    Record("Expired", MessageDeliveryState.Expired, expiry);
                }
                continue;
            }

            // A crash after this commit cannot be distinguished from a lost acknowledgement.
            count++;
            long retryAt = Math.Min(expiry, nowUnixSeconds + ComputeBackoffSeconds(count));
            Record("Uncertain", MessageDeliveryState.Uncertain, retryAt);
            RelayPutResult result;
            try
            {
                result = await transport.PutInboxAsync(attempt.TargetDeviceId, writeCapability, attempt.DeliveryId,
                    attempt.SealedBytes, attempt.PayloadDigest, expiry, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException ||
                (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                uncertain = true;
                continue;
            }

            if (result.Accepted)
            {
                anyAccepted = true;
                Record("Accepted", MessageDeliveryState.Sent, nowUnixSeconds);
            }
            else if (result.IsConflict)
            {
                conflict = true;
                Record("Conflict", MessageDeliveryState.Failed, nowUnixSeconds);
            }
            else
            {
                anyPending = true;
                if (result.RetryAfterSeconds is long delay)
                    retryAt = Math.Min(expiry, nowUnixSeconds + Math.Clamp(delay, 1, EnvelopeTtlSeconds));
                if (attempt.Status == "Uncertain")
                {
                    uncertain = true;
                    Record("Uncertain", MessageDeliveryState.Uncertain, retryAt);
                }
                else
                {
                    Record("Sealed", MessageDeliveryState.Queued, retryAt);
                }
            }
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
