using System.Security.Cryptography;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    private const string MessageTooLong = "This message is too long. Shorten it and try again.";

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
                throw;
            }
            catch (ServiceBusyException ex)
            {
                // A busy service will answer the same way for the next peer.
                // Finish this pass, then carry the wait back to the caller.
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
        foreach (var peer in peers)
        {
            await TryStepAsync("one conversation", async () =>
            {
                var (received, pending, sealedPending) =
                    await ReceiveFromPeerCoreAsync(own, peer, token).ConfigureAwait(false);
                changed |= received > 0 || pending > 0 || sealedPending;
            }).ConfigureAwait(false);
        }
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
        var peer=await RefreshPeerDirectoryAsync(peerId,token).ConfigureAwait(false);
        EnsureContactProofs(own,peer);
        byte[] gid=PairingCeremony.DeriveCanonicalDirectGroupId(own.Chain.AccountId,peerId,own.Chain.RecoveryGeneration,peer.Chain.RecoveryGeneration);
        string gidHex=Convert.ToHexString(gid);
        bool sealedPending=vault.FailPendingSendsOutside(gidHex,peerId);
        await SendIntroductionAsync(peerId,gid,own,peer,token).ConfigureAwait(false);
        if(!vault.HasMlsGroupSession(gid))return (0,0,sealedPending);
        int count=await ReconcileOrderedEpochsAsync(gid,own,peer,token).ConfigureAwait(false);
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
