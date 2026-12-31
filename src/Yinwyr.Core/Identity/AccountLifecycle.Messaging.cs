using System.Net.WebSockets;
using System.Security.Cryptography;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    private const string MessageTooLong = "This message is too long. Shorten it and try again.";
    private int nextInboxBatch;

    // Keeps only an already-connected wake WebSocket open after the vault locks.
    // Neither the vault key, signing key, nor session token is retained by the handle.
    public async Task<LockedWakeHandle?> OpenLockedWakeAsync(Action onWake, Action? onClosed = null,
        CancellationToken ct = default)
    {
        ClientWebSocket? socket = null;
        try
        {
            socket = await RunAsync(token =>
            {
                RequireServiceSession();
                return Task.FromResult(wire.CreateWakeSocket());
            }, ct).ConfigureAwait(false);
            await wire.ConnectWakeSocketAsync(socket, ct).ConfigureAwait(false);
            var handle = new LockedWakeHandle(socket, onWake, onClosed);
            socket = null;
            return handle;
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or
            System.Net.WebSockets.WebSocketException or HttpRequestException or IOException)
        {
            socket?.Dispose();
            return null;
        }
    }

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
        if (System.Text.Encoding.UTF8.GetByteCount(body) > AuthenticatedAppEvent.MaxBodyUtf8Bytes)
            return new SendOutcome("", MessageDeliveryState.Failed, MessageTooLong);
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var queued=await Task.Run(()=>vault.QueuePendingTextSend(peerId,expectedChatId,body,replyTo,now,draftRevision),ct)
            .ConfigureAwait(false);
        if (queued is not { EventId.Length: > 0 }) return queued??new SendOutcome("",MessageDeliveryState.Failed,
            "Couldn't send to this contact.");
        stored?.Invoke();
        return await RunAsync(async token=>
        {
            // The send ahead of this one may have taken it along.
            if (vault.ReadSendOutcome(queued.EventId) is { State: not MessageDeliveryState.Queued } settled) return settled;
            bool reached=false;
            try
            {
                RequireServiceSession();
                var own=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
                if (vault.LoadOutgoingIntroduction(peerId) is not null) await ReadIntroductionsAsync(own, token).ConfigureAwait(false);
                await ReceiveFromPeerCoreAsync(own,peerId,token).ConfigureAwait(false);
                reached=true;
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
            var outcome=vault.ReadSendOutcome(queued.EventId)??queued;
            // Still queued although the service answered: it waits for the other person or for a device, not for a connection.
            return reached && outcome.State==MessageDeliveryState.Queued ? outcome with { State=MessageDeliveryState.WaitingProof } : outcome;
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
            // First, because withdrawing removes what identifies the upload.
            if (HasUpload(chatId, messageId)) await DeleteUploadCoreAsync(chatId, messageId, token).ConfigureAwait(false);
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
        await TryRotateDirectGroupForPcsAsync(gid,own,peer,ct).ConfigureAwait(false);
        return (gid,own,peer);
    }

    public Task<int> ReceiveDirectMessagesAsync(byte[] peerAccountId,CancellationToken ct=default)
    {
        byte[] peerId=peerAccountId.ToArray();
        return RunAsync(async token=>
        {
            RequireServiceSession();
            var own=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            var (received,_,_)=await ReceiveFromPeerCoreAsync(own,peerId,token).ConfigureAwait(false);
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
        var own = await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
        if (!own.OwnDeviceActive) throw new DeviceRemovedException();
        bool changed = false;
        long? busyRetryAfterSeconds = null;

        // One unhealthy conversation must not block the others in this pass.
        async Task TryStepAsync(string step, Func<Task> action)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (SessionExpiredException)
            {
                ClearSession();
                // Revocation can land after the first directory read and before an inbox request.
                var current = await TryReadDirectoryAfterRefusalAsync(token).ConfigureAwait(false);
                if (current is { OwnDeviceActive: false })
                    throw new DeviceRemovedException(current.Chain.IsRetired ? "This account was closed." : "This device was removed from your account.");
                throw;
            }
            catch (DeviceRemovedException)
            {
                ClearSession();
                throw;
            }
            catch (ServiceBusyException ex)
            {
                if (ex.RetryAfterSeconds is long retryAfter)
                    busyRetryAfterSeconds = Math.Max(busyRetryAfterSeconds ?? 0, retryAfter);
                Skipped(ex);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or System.Net.WebSockets.WebSocketException ||
                UntrustedInput.IsRejection(ex))
            {
                Skipped(ex);
            }

            void Skipped(Exception ex)
            {
                // It may have stored something before it failed.
                changed = true;
                System.Diagnostics.Trace.TraceWarning($"Inbox sync skipped {step} ({ex.GetType().Name}).");
            }
        }

        if (AccountAvailability.CanLinkDevices && own.Chain.ActiveDevices.Count > 1 &&
            (requestedPeers is null || vault.HasPendingOwnerSync()))
        {
            await TryStepAsync("owner sync", async () =>
            {
                await sync.SynchronizeAsync(own, token).ConfigureAwait(false);
                changed = true;
            }).ConfigureAwait(false);
        }
        await TryStepAsync("introductions", async () => changed |= await ReadIntroductionsAsync(own, token).ConfigureAwait(false) > 0)
            .ConfigureAwait(false);
        // Read after the introductions, so a chat they just opened is received in this pass.
        var peers = vault.LoadDirectPeerIds();
        if (requestedPeers is not null)
        {
            var requested = requestedPeers.Select(Convert.ToHexString).ToHashSet(StringComparer.Ordinal);
            peers = [.. peers.Where(p => requested.Contains(Convert.ToHexString(p)))];
        }
        // Rotate after a throttled pass. Always visit the full list, even if contacts changed.
        int start = requestedPeers is null && nextInboxBatch < peers.Count ? nextInboxBatch : 0;
        int completed = 0;
        var ordered = start == 0 ? peers : peers.Skip(start).Concat(peers.Take(start));
        foreach (var batch in ordered.Chunk(YinwyrWireClient.MaxOrderChecks))
        {
            if (busyRetryAfterSeconds.HasValue) break;
            if (requestedPeers is null) nextInboxBatch = (start + completed) % peers.Count;
            completed += batch.Length;
            var ready = new List<DirectInbox>();
            // One witness request per group of peers instead of one per chat. A group the
            // witness will not batch falls back to the per-account request inside the fast path.
            foreach (var group in batch.Chunk(FreshnessEvaluator.MaxAccountsPerBatch))
            {
                if (busyRetryAfterSeconds.HasValue) break;
                FreshnessBatch? freshness = null;
                await TryStepAsync("witness heads", async () =>
                    freshness = await FetchPeerFreshnessBatchAsync(group, token).ConfigureAwait(false)).ConfigureAwait(false);
                foreach (var peerId in group)
                {
                    if (busyRetryAfterSeconds.HasValue) break;
                    await TryStepAsync("one conversation", async () =>
                    {
                        var inbox = await PrepareDirectInboxAsync(own, peerId, token, freshness).ConfigureAwait(false);
                        changed |= inbox.SealedPending;
                        if (vault.HasMlsGroupSession(inbox.GroupId)) ready.Add(inbox);
                    }).ConfigureAwait(false);
                }
            }
            if (ready.Count == 0 || busyRetryAfterSeconds.HasValue) continue;

            HashSet<string>? emptyParents = null;
            if (ready.Count > 1)
            {
                bool complete = false;
                await TryStepAsync("direct inbox", async () =>
                {
                    // A staged advance owns the parent state. Leave its mail on the relay.
                    var contexts = ready.Where(x => !vault.HasPendingGroupAdvance(x.GroupId))
                        .Select(x => new PeerMessagingContext(Convert.ToHexString(x.GroupId), x.GroupId,
                            x.Peer.Chain, x.Peer.Freshness)).ToArray();
                    var engine = AttachEngineCallbacks(new MessagingEngine(vault, wire));
                    var result = await engine.DrainDirectEpochsAsync(own.Chain, contexts, own.Freshness,
                        DateTimeOffset.UtcNow.ToUnixTimeSeconds(), token).ConfigureAwait(false);
                    changed |= result.ProcessedCount > 0;
                    if (result.ExhaustedScanBudget)
                        throw new InvalidOperationException("Inbox backlog exceeds the safe epoch transition scan budget; retry after draining.");
                    try { emptyParents = await CheckDirectOrdersAsync(own, ready, token).ConfigureAwait(false); }
                    catch (GroupOrderingDisabledException)
                    {
                        // Only the per-chat path can decide whether this epoch requires ordering.
                        emptyParents = null;
                    }
                    complete = true;
                }).ConfigureAwait(false);
                if (!complete) continue;
            }
            foreach (var inbox in ready)
            {
                if (busyRetryAfterSeconds.HasValue) break;
                await TryStepAsync("one conversation", async () =>
                {
                    var (received, pending, sealedPending) =
                        await FinishDirectInboxAsync(own, inbox, emptyParents, token).ConfigureAwait(false);
                    changed |= received > 0 || pending > 0 || sealedPending;
                }).ConfigureAwait(false);
            }
        }
        if (requestedPeers is null && !busyRetryAfterSeconds.HasValue) nextInboxBatch = 0;
        // Due group outbox work drains in the same account-scoped pass as every other
        // outbox, so a group send queued offline retries without reopening the chat.
        // The flush gate makes this safe alongside the UI's immediate-flush trigger.
        if (vault.LoadDuePendingGroupSends(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 1).Count > 0)
            await TryStepAsync("group outbox", async () =>
            {
                changed |= (await FlushPendingGroupSendsWithResultAsync(token).ConfigureAwait(false)).WorkspaceChanged;
            }).ConfigureAwait(false);
        foreach (byte[] peer in vault.LoadBlockedPeersWithGrant())
            await TryStepAsync("one block", () => RevokeMailboxGrantAsync(peer, token)).ConfigureAwait(false);
        await TryStepAsync("profile", () => FlushPendingProfileUpdateAsync(own, token)).ConfigureAwait(false);
        if (requestedPeers is null) await TryStepAsync("KeyPackages", () => TopUpKeyPackagesAsync(token)).ConfigureAwait(false);
        var newMessages = vault.TakeNewMessages();
        return new InboxSyncResult(changed || newMessages.Count > 0, newMessages, busyRetryAfterSeconds);
    }

    private async Task<(int Received,int Pending,bool PendingSealed)> ReceiveFromPeerCoreAsync(WitnessedDirectory own,byte[] peerId,CancellationToken token)
    {
        var inbox = await PrepareDirectInboxAsync(own, peerId, token).ConfigureAwait(false);
        if (!vault.HasMlsGroupSession(inbox.GroupId)) return (0, 0, inbox.SealedPending);
        return await FinishDirectInboxAsync(own, inbox, null, token).ConfigureAwait(false);
    }

    // Gathers the stored heads for a group of peers, asks the witness once, and evaluates every
    // entry as soon as the reply lands. An account that cannot be batched is left out, so the
    // fast path asks for it alone and still fails closed.
    private async Task<FreshnessBatch?> FetchPeerFreshnessBatchAsync(IReadOnlyList<byte[]> peerIds, CancellationToken ct)
    {
        var verifier=witness;
        if(verifier is null)return null;
        var requests=new List<WitnessHeadRequest>(peerIds.Count);
        var prepared=new Dictionary<string,(ControlChainState Chain,PeerCheckpoint Checkpoint)>(StringComparer.Ordinal);
        foreach (byte[] peerId in peerIds)
        {
            var contact=vault.FindContact(peerId);
            if(contact is null || contact.Trust is not (FriendTrustState.Verified or FriendTrustState.Pinned))continue;
            if(vault.ReadPeerCheckpoint(peerId) is not { } checkpoint)continue;
            var chain=ReplayStoredPeerLog(peerId,RecoveryKeyCodec.ComputeRootFingerprint(contact.RecoveryPublicKey),checkpoint);
            if(chain is null)continue;
            requests.Add(new WitnessHeadRequest(peerId.ToArray(),chain.HeadDigest,RandomNumberGenerator.GetBytes(16)));
            prepared[Convert.ToHexString(peerId)]=(chain,checkpoint);
        }
        if(requests.Count==0)return null;

        var outcomes=await verifier.FetchFreshCommitmentsAsync(requests,ct).ConfigureAwait(false);
        if(outcomes is null)return null;

        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var proofs=new Dictionary<string,FreshnessProof>(StringComparer.Ordinal);
        for (int i=0;i<requests.Count && i<outcomes.Count;i++)
        {
            var outcome=outcomes[i];
            if(!outcome.AccountId.AsSpan().SequenceEqual(requests[i].AccountId))continue;
            if(outcome.Status!=WitnessBatchStatus.Verified || outcome.Commitment is null)continue;
            string hex=Convert.ToHexString(requests[i].AccountId);
            var (chain,checkpoint)=prepared[hex];
            proofs[hex]=new FreshnessProof(chain,FreshnessEvaluator.Evaluate(chain,outcome.Commitment,requests[i].Nonce,
                verifier.WitnessPublicKey,now,checkpoint.WitnessTimestamp,checkpoint.DeletionFloor));
        }
        return proofs.Count==0?null:new FreshnessBatch(proofs);
    }

    private sealed record DirectInbox(byte[] PeerId, WitnessedContact Peer, byte[] GroupId, bool SealedPending);

    private async Task<DirectInbox> PrepareDirectInboxAsync(WitnessedDirectory own, byte[] peerId, CancellationToken token,
        FreshnessBatch? batch = null)
    {
        var peer=await RefreshPeerDirectoryAsync(peerId,token,batch).ConfigureAwait(false);
        EnsureContactProofs(own,peer);
        byte[] gid=PairingCeremony.DeriveCanonicalDirectGroupId(own.Chain.AccountId,peerId,own.Chain.RecoveryGeneration,peer.Chain.RecoveryGeneration);
        string gidHex=Convert.ToHexString(gid);
        bool sealedPending=vault.FailPendingSendsOutside(gidHex,peerId);
        await SendIntroductionAsync(peerId,gid,own,peer,token).ConfigureAwait(false);
        return new DirectInbox(peerId, peer, gid, sealedPending);
    }

    private async Task<(int Received, int Pending, bool PendingSealed)> FinishDirectInboxAsync(
        WitnessedDirectory own, DirectInbox inbox, HashSet<string>? emptyParents, CancellationToken token)
    {
        var (peerId, peer, gid, sealedPending) = inbox;
        string gidHex = Convert.ToHexString(gid);
        // An order change after the shared scan needs a fresh drain before replacing keys.
        int count = 0;
        if (emptyParents is null || await ResolveOrderAsync(gid, own, peer, false, token, emptyParents).ConfigureAwait(false)
            == OrderResult.NeedsDrain)
            count = await ReconcileOrderedEpochsAsync(gid, own, peer, token).ConfigureAwait(false);
        var engine=AttachEngineCallbacks(new MessagingEngine(vault,wire));
        // Delivery receipts and pending outbound attempts use the same verified per-device grants.
        EnsureContactProofs(own,peer);
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        sealedPending|=vault.HasPendingSends(gidHex)&&vault.SetPendingSendNote(gidHex,DescribeMissingDevice(gid,own,peer));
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
                    if (MessagingEngine.DescribeTrustRefusal(vault.FindContact(peerId)?.Trust) is { } reason)
                    {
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
                vault.UpdatePendingAttachmentSendState(intent.ChatId, intent.EventId, MessageDeliveryState.Failed, "Couldn't send.");
                sealedPending = true;
            }
        }
        int pendingOutbox=await engine.RetryPendingOutboxAsync(own.Chain,peer.Chain,own.Freshness,peer.Freshness,
            now,token).ConfigureAwait(false);
        return (count,pendingOutbox,sealedPending);
    }

    // Nothing can go out while a device on either side isn't part of the chat, so say whose it is.
    private string? DescribeMissingDevice(byte[] gid,WitnessedDirectory own,WitnessedContact peer)
    {
        using var group=vault.LoadMlsGroupSession(gid);
        if(group is null) return null;
        bool Joined(byte[] device) => group.TryFindLeafForDevice(device,out _);
        if(!own.Chain.ActiveDevices.All(d=>Joined(d.DeviceId)))
            return "One of your devices isn't in this chat yet. Add it from Your devices in this chat.";
        // With one device, a missing grant only means they haven't answered a first message yet.
        if(peer.Chain.ActiveDevices.Count==1) return null;
        foreach(var device in peer.Chain.ActiveDevices)
        {
            byte[]? grant=vault.ReadPeerMailboxCapability(peer.Chain.AccountId,device.DeviceId,peer.Chain.RecoveryGeneration);
            if(grant is not null) CryptographicOperations.ZeroMemory(grant);
            if(grant is null || !Joined(device.DeviceId)) return "They are adding another device. Your messages send once it's ready.";
        }
        return null;
    }

    public Task<bool> CancelPendingTextSendAsync(string chatId,string eventId,CancellationToken ct=default) =>
        RunAsync(token=>Task.FromResult(vault.CancelPendingTextSend(chatId,eventId)),ct);

    public Task<bool> RetryPendingTextSendAsync(string chatId,string eventId,CancellationToken ct=default) =>
        RunAsync(token=>Task.FromResult(vault.RetryPendingTextSend(chatId,eventId)),ct);
}

// Holds an already-connected wake WebSocket while a High risk vault is closed.
// Keeps zero vault, signing, or session credentials in memory.
public sealed class LockedWakeHandle : IDisposable
{
    private readonly ClientWebSocket socket;
    private readonly CancellationTokenSource stop = new();
    private int disposed;

    internal LockedWakeHandle(ClientWebSocket socket, Action onWake, Action? onClosed)
    {
        this.socket = socket;
        _ = RunAsync(onWake, onClosed);
    }

    private async Task RunAsync(Action onWake, Action? onClosed)
    {
        try
        {
            await YinwyrWireClient.ReadWakeSignalsAsync(socket, _ =>
            {
                onWake();
                return Task.CompletedTask;
            }, stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException or IOException)
        {
        }
        finally
        {
            socket.Dispose();
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                stop.Dispose();
                onClosed?.Invoke();
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { stop.Cancel(); } catch (ObjectDisposedException) { }
        try { socket.Dispose(); } catch (ObjectDisposedException) { }
        stop.Dispose();
    }
}
