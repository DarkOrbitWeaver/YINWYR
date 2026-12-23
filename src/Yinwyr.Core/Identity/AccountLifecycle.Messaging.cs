using System.Security.Cryptography;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    public async Task ListenForInboxWakeAsync(Func<CancellationToken, Task> refresh, CancellationToken ct)
    {
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime);
        using var socket = await RunAsync(token =>
        {
            RequireServiceSession();
            long seconds = Math.Max(0, SessionExpiresAtUnixSeconds - DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            connection.CancelAfter(TimeSpan.FromSeconds(seconds));
            // Sign the handshake while session and proof-key changes are serialized.
            return Task.FromResult(wire.CreateWakeSocket());
        }, connection.Token).ConfigureAwait(false);

        // Catch up after subscribing so a message arriving during connect is not missed.
        await wire.ConnectWakeSocketAsync(socket, connection.Token).ConfigureAwait(false);
        await refresh(connection.Token).ConfigureAwait(false);
        await YinwyrWireClient.ReadWakeSignalsAsync(socket, refresh, connection.Token).ConfigureAwait(false);
    }

    public Task<SendOutcome> ForwardDirectTextAsync(byte[] peerAccountId, string chatId, string sourceChatId,
        string sourceEventId, string reviewedText, CancellationToken ct = default)
    {
        byte[] peerId = peerAccountId.ToArray();
        return RunAsync(async token =>
        {
            var (gid, own, peer) = await PrepareDirectSendAsync(peerId, chatId, token).ConfigureAwait(false);
            return await new MessagingEngine(vault, wire).EnqueueForwardedTextAsync(chatId, gid, peerId,
                own.Chain, peer.Chain, own.Freshness, peer.Freshness, sourceChatId, sourceEventId, reviewedText,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(), token).ConfigureAwait(false);
        }, ct);
    }

    // The text is stored before any network work, so it survives a crash and can show while it is sent.
    // An offline or expired-session send stays stored and is sealed by the next online sync pass. Other
    // failures surface, and the text stays stored then too.
    public async Task<SendOutcome> SendDirectTextAsync(byte[] peerAccountId,string body,string? replyTo=null,
        CancellationToken ct=default,string? expectedChatId=null,long draftRevision=0,Action? stored=null)
    {
        byte[] peerId=peerAccountId.ToArray();
        body=MessageText.Normalize(body);
        // No conversation yet (new Pinned person, or a verified friend whose
        // setup never finished): the first text goes out as an introduction
        // instead of queueing behind a handshake that may never happen.
        // Replies and later texts (an introduction is already queued) keep
        // the normal pending-send path below.
        if (replyTo is null &&
            (expectedChatId is null || string.Equals(expectedChatId, Convert.ToHexString(peerId), StringComparison.OrdinalIgnoreCase)))
        {
            using var setup = vault.LoadDirectSetup(peerId);
            var contact = vault.FindContact(peerId);
            if ((setup is null || !setup.Completed) && contact is not null &&
                contact.Trust is FriendTrustState.Verified or FriendTrustState.Pinned &&
                vault.LoadIntroductionOutbox(peerId) is null)
            {
                byte[]? fingerprint = null;
                try { fingerprint = Convert.FromHexString(contact.VerificationFingerprint); }
                catch (FormatException) { }
                var introduced = await IntroduceToAsync(peerId, fingerprint, body, ct).ConfigureAwait(false);
                stored?.Invoke();
                return introduced;
            }
        }
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var queued=await Task.Run(()=>vault.QueuePendingTextSend(peerId,expectedChatId,body,replyTo,now,draftRevision),ct)
            .ConfigureAwait(false);
        if (queued is not { EventId.Length: > 0 }) return queued??new SendOutcome("",MessageDeliveryState.Failed,
            "Couldn't send to this contact. Check their verification, then try again.");
        stored?.Invoke();
        return await RunAsync(async token=>
        {
            // The send ahead of this one may have taken it along.
            if (vault.ReadSendOutcome(queued.EventId) is { State: not MessageDeliveryState.Queued } settled) return settled;
            try
            {
                RequireServiceSession();
                var own=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
                await ProcessIntroductionsCoreAsync(own, token).ConfigureAwait(false);
                await ReceiveFromPeerCoreAsync(own,peerId,token).ConfigureAwait(false);
            }
            catch (SessionExpiredException)
            {
                ClearSession();
            }
            catch (ServiceClockException)
            {
                // Thrown after the text is already queued above, so the user
                // sees the clock message now and the send retries later.
                throw;
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                (ex is HttpRequestException or IOException or System.Net.WebSockets.WebSocketException or OperationCanceledException)) { }
            return vault.ReadSendOutcome(queued.EventId)??queued;
        },ct).ConfigureAwait(false);
    }

    public Task<SendOutcome> SendDirectReactionAsync(byte[] peerAccountId,string chatId,string messageId,string reaction,
        CancellationToken ct=default)
    {
        byte[] peerId=peerAccountId.ToArray();
        return RunAsync(async token=>
        {
            var (gid,own,peer)=await PrepareDirectSendAsync(peerId,chatId,token).ConfigureAwait(false);
            return await new MessagingEngine(vault,wire).EnqueueAndSendReactionAsync(chatId,gid,peerId,
                own.Chain,peer.Chain,own.Freshness,peer.Freshness,messageId,reaction,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(),token).ConfigureAwait(false);
        },ct);
    }

    public Task<SendOutcome> EditDirectMessageAsync(byte[] peerAccountId, string chatId, string messageId,
        string body, MessageRevision revision, CancellationToken ct = default)
    {
        byte[] peerId = peerAccountId.ToArray();
        body = MessageText.Normalize(body);
        return RunAsync(async token =>
        {
            var (gid, own, peer) = await PrepareDirectSendAsync(peerId, chatId, token).ConfigureAwait(false);
            return await new MessagingEngine(vault, wire).EnqueueAndSendEditAsync(chatId, gid, peerId,
                own.Chain, peer.Chain, own.Freshness, peer.Freshness, messageId, body,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(), token, expectedRevision: revision).ConfigureAwait(false);
        }, ct);
    }

    public Task<SendOutcome> WithdrawDirectMessageAsync(byte[] peerAccountId, string chatId, string messageId,
        CancellationToken ct = default)
    {
        byte[] peerId = peerAccountId.ToArray();
        return RunAsync(async token =>
        {
            var (gid, own, peer) = await PrepareDirectSendAsync(peerId, chatId, token).ConfigureAwait(false);
            return await new MessagingEngine(vault, wire).EnqueueAndSendWithdrawAsync(chatId, gid, peerId,
                own.Chain, peer.Chain, own.Freshness, peer.Freshness, messageId,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(), token).ConfigureAwait(false);
        }, ct);
    }

    private async Task<(byte[] GroupId,WitnessedDirectory Own,WitnessedContact Peer)> PrepareDirectSendAsync(
        byte[] peerId,string? expectedChatId,CancellationToken ct)
    {
        RequireServiceSession();
        var own=await RefreshDirectoryCoreAsync(ct).ConfigureAwait(false);
        var peer=await RefreshPeerDirectoryAsync(peerId,ct).ConfigureAwait(false);
        EnsureContactProofs(own,peer);
        byte[] gid=PairingCeremony.DeriveCanonicalDirectGroupId(own.Chain.AccountId,peerId,own.Chain.RecoveryGeneration,peer.Chain.RecoveryGeneration);
        if(expectedChatId is not null && !string.Equals(expectedChatId,Convert.ToHexString(gid),StringComparison.Ordinal))
            throw new CryptographicException("This conversation belongs to a retired identity generation.");
        await ReconcileOrderedEpochsAsync(gid,own,peer,ct).ConfigureAwait(false);
        return (gid,own,peer);
    }

    public Task<int> ReceiveDirectMessagesAsync(byte[] peerAccountId,CancellationToken ct=default)
    {
        byte[] peerId=peerAccountId.ToArray();
        return RunAsync(async token=>
        {
            RequireServiceSession();
            var own=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            var (received,_,_,_)=await ReceiveFromPeerCoreAsync(own,peerId,token).ConfigureAwait(false);
            return received;
        },ct);
    }

    // One own-directory refresh per wake pass. Each peer still gets its own
    // directory proof, epoch reconciliation, receive drain and outbox retry.
    public Task<InboxSyncResult> SyncDirectInboxesAsync(CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            RequireServiceSession();
            return await SyncDirectPeersCoreAsync(null, token).ConfigureAwait(false);
        }, ct);

    // Retry only conversations that still hold pending outbound work. This keeps a
    // single stuck item from refreshing every unrelated chat in the workspace.
    public Task<InboxSyncResult> SyncPendingDirectInboxesAsync(CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            RequireServiceSession();
            return await SyncDirectPeersCoreAsync(vault.LoadPendingOutboundPeerIds(), token).ConfigureAwait(false);
        }, ct);

    private async Task<InboxSyncResult> SyncDirectPeersCoreAsync(IReadOnlyList<byte[]>? requestedPeers,
        CancellationToken token)
    {
        var summaries = vault.BuildWorkspaceSnapshot(false, false, summariesOnly: true).Conversations
            .Where(c => c.Kind == ConversationKind.Direct && (c.Trust is FriendTrustState.Verified or FriendTrustState.Pinned) &&
                c.PeerAccountId is not null)
            .ToArray();
        byte[][] peers;
        if (requestedPeers is null)
        {
            peers = summaries.Select(c => Convert.FromHexString(c.PeerAccountId!))
                .DistinctBy(Convert.ToHexString).ToArray();
        }
        else
        {
            var verified = summaries.Select(c => c.PeerAccountId!).ToHashSet(StringComparer.Ordinal);
            peers = requestedPeers
                .Select(Convert.ToHexString)
                .Where(verified.Contains)
                .Distinct(StringComparer.Ordinal)
                .Select(Convert.FromHexString)
                .ToArray();
        }
        var own = await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
        bool changed = false;
        long? busyRetryAfterSeconds = null;
        var receivedChats = new List<InboxSyncChat>();
        try
        {
            int introduced = await ProcessIntroductionsCoreAsync(own, token).ConfigureAwait(false);
            if (introduced > 0) changed = true;
        }
        catch (ServiceBusyException ex)
        {
            if (ex.RetryAfterSeconds is long retryAfter)
                busyRetryAfterSeconds = Math.Max(busyRetryAfterSeconds ?? 0, retryAfter);
            System.Diagnostics.Trace.TraceWarning($"Introduction poll skipped ({ex.GetType().Name}).");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or
            System.Net.WebSockets.WebSocketException or InvalidOperationException or InvalidDataException or CryptographicException)
        {
            System.Diagnostics.Trace.TraceWarning($"Introduction poll skipped ({ex.GetType().Name}).");
        }
        if (peers.Length == 0) return new InboxSyncResult(changed, receivedChats, busyRetryAfterSeconds);
        foreach (var peer in peers)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var (received, pending, sealedPending, chatId) =
                    await ReceiveFromPeerCoreAsync(own, peer, token).ConfigureAwait(false);
                if (received > 0)
                {
                    changed = true;
                    var summary = summaries.FirstOrDefault(c => c.Id == chatId);
                    string preview = vault.ReadLatestIncomingPreview(chatId) ?? "";
                    receivedChats.Add(new InboxSyncChat(chatId, received, summary?.IsMuted == true, preview));
                }
                if (pending > 0 || sealedPending) changed = true;
            }
            catch (SessionExpiredException)
            {
                ClearSession();
                throw;
            }
            catch (ServiceBusyException ex)
            {
                // A busy service will answer the same way for the next peer.
                // Finish this pass, then carry the wait back to the caller.
                if (ex.RetryAfterSeconds is long retryAfter)
                    busyRetryAfterSeconds = Math.Max(busyRetryAfterSeconds ?? 0, retryAfter);
                System.Diagnostics.Trace.TraceWarning($"Inbox sync skipped one conversation ({ex.GetType().Name}).");
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or
                System.Net.WebSockets.WebSocketException or InvalidOperationException or InvalidDataException or CryptographicException)
            {
                // One unhealthy conversation must not block the other chats in this pass.
                System.Diagnostics.Trace.TraceWarning($"Inbox sync skipped one conversation ({ex.GetType().Name}).");
            }
        }
        return new InboxSyncResult(changed, receivedChats, busyRetryAfterSeconds);
    }

    private async Task<(int Received,int Pending,bool PendingSealed,string ChatId)> ReceiveFromPeerCoreAsync(WitnessedDirectory own,byte[] peerId,CancellationToken token)
    {
        var peer=await RefreshPeerDirectoryAsync(peerId,token).ConfigureAwait(false);
        EnsureContactProofs(own,peer);
        byte[] gid=PairingCeremony.DeriveCanonicalDirectGroupId(own.Chain.AccountId,peerId,own.Chain.RecoveryGeneration,peer.Chain.RecoveryGeneration);
        int count=await ReconcileOrderedEpochsAsync(gid,own,peer,token).ConfigureAwait(false);
        var engine=new MessagingEngine(vault,wire);
        // Delivery receipts and pending outbound attempts use the same verified per-device grants.
        EnsureContactProofs(own,peer);
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string gidHex=Convert.ToHexString(gid);
        bool sealedPending=false;
        sealedPending|=vault.FailPendingSendsOutside(gidHex,peerId);
        foreach(var intent in vault.LoadPendingTextSends(chatId:gidHex,peerAccountId:peerId,includeFailed:false))
        {
            token.ThrowIfCancellationRequested();
            if (intent.ReplyToId is not null && !vault.IsReplyTargetAvailable(intent.ChatId, intent.ReplyToId))
            {
                vault.UpdatePendingTextSendState(intent.ChatId, intent.EventId, MessageDeliveryState.Failed,
                    EncryptedVault.ReplyTargetUnavailableMessage);
                sealedPending = true;
                continue;
            }
            var outcome=await engine.EnqueueAndSendTextAsync(intent.ChatId,gid,peerId,own.Chain,peer.Chain,
                own.Freshness,peer.Freshness,intent.Body,intent.ReplyToId,now,token,
                existingEventId:intent.EventId,eventCreatedAtUnixSeconds:intent.CreatedAtUnixSeconds,
                eventLogicalSequence:intent.LogicalSequence).ConfigureAwait(false);
            if(outcome.EventId.Length>0)
                sealedPending=true;
            else if(outcome.State==MessageDeliveryState.Failed)
            {
                // Fail closed on a permanent authority or membership rejection; retry after review.
                vault.UpdatePendingTextSendState(intent.ChatId,intent.EventId,MessageDeliveryState.Failed,
                    outcome.ErrorMessage??"Couldn't send.");
                sealedPending=true;
            }
        }
        foreach (var intent in vault.LoadPendingAttachmentSends(chatId: gidHex, peerAccountId: peerId, includeFailed: false))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                async Task<DirectSendAuthority> Refresh(CancellationToken inner)
                {
                    var currentOwn = await RefreshDirectoryCoreAsync(inner).ConfigureAwait(false);
                    var currentPeer = await RefreshPeerDirectoryAsync(peerId, inner).ConfigureAwait(false);
                    EnsureContactProofs(currentOwn, currentPeer);
                    byte[] canonical = PairingCeremony.DeriveCanonicalDirectGroupId(currentOwn.Chain.AccountId,
                        peerId, currentOwn.Chain.RecoveryGeneration, currentPeer.Chain.RecoveryGeneration);
                    if (!canonical.AsSpan().SequenceEqual(gid))
                        throw new InvalidOperationException("The conversation changed.");
                    return new DirectSendAuthority(currentOwn.Chain, currentPeer.Chain,
                        currentOwn.Freshness, currentPeer.Freshness);
                }
                var outcome = await engine.SendStagedAttachmentAsync(intent.ChatId, gid, peerId,
                    intent.AttachmentId, null, Refresh,
                    token, existingEventId: intent.EventId, eventCreatedAtUnixSeconds: intent.CreatedAtUnixSeconds,
                    eventLogicalSequence: intent.LogicalSequence).ConfigureAwait(false);
                if (outcome.EventId.Length > 0)
                {
                    sealedPending = true;
                }
                else if (outcome.State == MessageDeliveryState.Failed)
                {
                    vault.UpdatePendingAttachmentSendState(intent.ChatId, intent.EventId, MessageDeliveryState.Failed,
                        outcome.ErrorMessage ?? "Couldn't send.");
                    sealedPending = true;
                }
                else if (outcome.State == MessageDeliveryState.WaitingProof)
                {
                    var contact = vault.FindContact(peerId);
                    if (contact?.Trust is not (FriendTrustState.Verified or FriendTrustState.Pinned))
                    {
                        string reason = contact?.Trust switch
                        {
                            FriendTrustState.Blocked => "Contact is blocked.",
                            FriendTrustState.IdentityChanged => "Contact identity root changed; re-verification is required.",
                            _ => "Contact must be verified before sending."
                        };
                        vault.UpdatePendingAttachmentSendState(intent.ChatId, intent.EventId,
                            MessageDeliveryState.Failed, reason);
                        sealedPending = true;
                    }
                }
            }
            catch (Exception ex) when (ex is (InvalidOperationException and not SessionExpiredException) or InvalidDataException or CryptographicException)
            {
                // Session expiry is not a permanent rejection: leave the row
                // Queued for the next authenticated pass instead of failing it.
                vault.UpdatePendingAttachmentSendState(intent.ChatId, intent.EventId, MessageDeliveryState.Failed,
                    ex.Message.Length > 0 ? ex.Message : "Couldn't send.");
                sealedPending = true;
            }
        }
        int pendingOutbox=await engine.RetryPendingOutboxAsync(own.Chain,peer.Chain,own.Freshness,peer.Freshness,
            now,token).ConfigureAwait(false);
        return (count,pendingOutbox,sealedPending,gidHex);
    }

    public Task<bool> CancelPendingTextSendAsync(string chatId,string eventId,CancellationToken ct=default) =>
        RunAsync(token=>Task.FromResult(vault.CancelPendingTextSend(chatId,eventId)),ct);

    public Task<bool> RetryPendingTextSendAsync(string chatId,string eventId,CancellationToken ct=default) =>
        RunAsync(token=>Task.FromResult(vault.RetryPendingTextSend(chatId,eventId)),ct);
}
