using System.Security.Cryptography;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Mls;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    public Task<bool> SynchronizeSiblingGrantsAsync(CancellationToken ct=default)=>RunAsync(async token=>
    {
        RequireServiceSession();
        var view=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
        return await sync.SynchronizeAsync(view,token).ConfigureAwait(false);
    },ct);

    // Exchanges grants and saved events with this account's other devices over the owner group.
    // When it runs is decided by AccountSyncCoordinator.
    private sealed class OwnerDeviceSync(AccountLifecycle lifecycle, EncryptedVault vault, YinwyrWireClient wire)
    {
        private const int OwnerRetryDelaySeconds = 60;

        internal async Task<bool> SynchronizeAsync(WitnessedDirectory view,CancellationToken ct)
        {
            var chain=view.Chain;
            long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if(!view.OwnDeviceActive||!view.Freshness.IsCurrentFor(chain,now))
                throw new CryptographicException("Current owner authority required.");
            if(chain.ActiveDevices.Count==1)return true;
            byte[] gid=OwnerGroupAdmission.GroupId(chain),local=vault.ReadDirectoryCheckpoint().DeviceId;
            using(var group=vault.LoadMlsGroupSession(gid))
                if(group is null)return false;
            bool reconciled=false;
            for(int i=0;i<8;i++)
            {
                await DrainOwnerInboxAsync(view,gid,local,ct).ConfigureAwait(false);
                if(!await lifecycle.AdvanceOrderedGroupAsync(gid,view,null,false,ct).ConfigureAwait(false))
                {reconciled=true;break;}
            }
            if(!reconciled)throw new InvalidOperationException("Additional owner epochs require reconciliation.");
            await vault.MessagingGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ulong epoch;
                using(var group=vault.LoadMlsGroupSession(gid))
                {
                    if(group is null || vault.HasPendingGroupAdvance(gid)||
                        !OwnerGroupAdmission.MatchesRoster(group,chain,local))return false;
                    epoch = group.GroupContext.Epoch;
                }
                bool outboxDrained = await FlushOwnerOutboxAsync(view, gid, local, epoch, ct).ConfigureAwait(false);
                bool complete=true;
                foreach(var device in chain.ActiveDevices.Where(d=>!d.DeviceId.AsSpan().SequenceEqual(local)))
                {
                    now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    if(!view.Freshness.IsCurrentFor(chain,now))throw new CryptographicException("Owner authority expired.");
                    var envelope=vault.LoadOwnerGrantEnvelope(device.DeviceId);
                    if (envelope is { Accepted: true } && envelope.Epoch == epoch && envelope.Expires > now &&
                        envelope.GroupId.AsSpan().SequenceEqual(gid))
                    {
                        byte[]? capability = vault.ReadSiblingCapability(device.DeviceId, chain.RecoveryGeneration);
                        if (capability is null) complete = false;
                        else CryptographicOperations.ZeroMemory(capability);
                        continue;
                    }
                    byte[] signed=await lifecycle.IssueSiblingGrantCoreAsync(view,device.DeviceId,ct).ConfigureAwait(false);
                    try
                    {
                        using var grant=SiblingMailboxGrant.Verify(signed,chain,device.DeviceId);
                        using var group=vault.LoadMlsGroupSession(gid)??throw new InvalidOperationException("Owner group unavailable.");
                        if(envelope is null||!envelope.IsCurrent(group,grant,now))
                        {
                            var control=new AuthenticatedAppEvent(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
                                gid,chain.AccountId,local,now,ApplicationEventKind.CapabilityRotation,"",null,now,null,signed);
                            byte[] encoded=control.Encode();
                            byte[] ciphertext;
                            try{ciphertext=group.SealBucketedApplicationMessage(encoded);}
                            finally{CryptographicOperations.ZeroMemory(encoded);}
                            envelope=new OwnerGrantEnvelope(device.DeviceId,gid,group.GroupContext.Epoch,grant.Id,grant.Generation,
                                RandomNumberGenerator.GetBytes(16),ciphertext,SHA384.HashData(ciphertext),checked(now+7*24*3600),false);
                            ct.ThrowIfCancellationRequested();
                            vault.StageOwnerGrantEnvelope(chain,view.Freshness,local,envelope,group,now);
                        }
                        if(!envelope.Accepted)
                        {
                            if(!view.Freshness.IsCurrentFor(chain,DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
                                throw new CryptographicException("Owner authority expired before grant publication.");
                            var result=await wire.PutOwnerEnvelopeAsync(envelope.Target,envelope.DeliveryId,envelope.Ciphertext,
                                envelope.Digest,envelope.Expires,ct).ConfigureAwait(false);
                            if(result.IsConflict)throw new CryptographicException("Owner grant delivery conflict.");
                            if(result.Accepted)vault.ConfirmOwnerGrantEnvelope(envelope);
                            else complete=false;
                        }
                        byte[]? received=vault.ReadSiblingCapability(device.DeviceId,chain.RecoveryGeneration);
                        if(received is null)complete=false;
                        else CryptographicOperations.ZeroMemory(received);
                    }
                    finally{CryptographicOperations.ZeroMemory(signed);}
                }
                return complete && outboxDrained;
            }
            finally{vault.MessagingGate.Release();}
        }

        private async Task<bool> FlushOwnerOutboxAsync(WitnessedDirectory view, byte[] gid, byte[] local, ulong epoch, CancellationToken ct)
        {
            var chain = view.Chain;
            var activeOther = chain.ActiveDevices
                .Where(d => !d.DeviceId.AsSpan().SequenceEqual(local))
                .Select(d => d.DeviceId)
                .ToArray();
            if (activeOther.Length == 0) return true;

            var pending = vault.LoadPendingOwnerSyncRows(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            if (pending.Count == 0) return true;

            bool complete = true;
            string savedChatId = EncryptedVault.DeriveSavedConversationId(chain.AccountId);
            byte[] savedGroupId = Convert.FromHexString(savedChatId);
            var uploaded = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in pending)
            {
                ct.ThrowIfCancellationRequested();
                if (!activeOther.Any(d => d.AsSpan().SequenceEqual(row.TargetDeviceId))) continue;
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (!view.Freshness.IsCurrentFor(chain, now))
                    throw new CryptographicException("Owner authority expired.");

                byte[]? deliveryId = row.DeliveryId;
                byte[]? sealedBytes = row.SealedBytes;
                byte[]? digest = row.PayloadDigest;
                long expiresAt = row.ExpiresAt ?? 0;

                if (deliveryId is null || sealedBytes is null || digest is null || expiresAt <= now ||
                    !PrivateMessage.TryPeekHeader(sealedBytes, out byte[] sealedGroup, out ulong sealedEpoch, out _) ||
                    sealedEpoch != epoch || !sealedGroup.AsSpan().SequenceEqual(gid))
                {
                    using var group = vault.LoadMlsGroupSession(gid);
                    if (group is null || vault.HasPendingGroupAdvance(gid) || !OwnerGroupAdmission.MatchesRoster(group, chain, local))
                        return false;
                    bool attachment = row.Kind == ApplicationEventKind.FileAttachment;
                    using var file = attachment ? vault.ReadMessageAttachment(savedChatId, row.EventId, savedGroupId) : null;
                    if (file is not null && !uploaded.Contains(row.EventId))
                    {
                        var descriptor = AttachmentManifest.Describe(file.Manifest, savedGroupId);
                        try
                        {
                            await AttachmentTransfer.UploadAsync(wire, descriptor, file.Ciphertext, ct).ConfigureAwait(false);
                        }
                        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.InsufficientStorage)
                        {
                            vault.DeferOwnerSyncRow(row, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + OwnerRetryDelaySeconds);
                            complete = false;
                            continue;
                        }
                        uploaded.Add(row.EventId);
                        now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    }
                    byte[] encoded;
                    try
                    {
                        var appEvent = new AuthenticatedAppEvent(
                            row.EventId, attachment ? savedGroupId : gid, chain.AccountId, local, row.LogicalSequence, row.Kind,
                            row.BodyText, row.TargetEventId, row.CreatedAt, null, file?.Manifest ?? row.BinaryPayload);
                        encoded = appEvent.Encode();
                    }
                    finally
                    {
                        if (row.BinaryPayload is { } payload) CryptographicOperations.ZeroMemory(payload);
                    }
                    try { sealedBytes = group.SealBucketedApplicationMessage(encoded); }
                    finally { CryptographicOperations.ZeroMemory(encoded); }
                    deliveryId = RandomNumberGenerator.GetBytes(16);
                    digest = SHA384.HashData(sealedBytes);
                    expiresAt = checked(now + 7 * 24 * 3600);
                    ct.ThrowIfCancellationRequested();
                    vault.StageOwnerSyncEnvelope(chain, view.Freshness, local, row, deliveryId, sealedBytes, digest, expiresAt, group, now);
                }

                if (!view.Freshness.IsCurrentFor(chain, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
                    throw new CryptographicException("Owner authority expired before saved sync.");
                var result = await wire.PutOwnerEnvelopeAsync(row.TargetDeviceId, deliveryId, sealedBytes, digest, expiresAt, ct).ConfigureAwait(false);
                if (result.IsConflict) throw new CryptographicException("Saved sync delivery conflict.");
                if (result.Accepted)
                    vault.ConfirmOwnerSyncEnvelope(row.EventId, row.TargetDeviceId, deliveryId, digest, activeOther);
                else
                {
                    vault.DeferOwnerSyncRow(row, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + OwnerRetryDelaySeconds);
                    complete = false;
                }
            }
            return complete;
        }

        private async Task DrainOwnerInboxAsync(WitnessedDirectory view,byte[] gid,byte[] local,CancellationToken ct)
        {
            var chain=view.Chain;
            await vault.MessagingGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if(vault.HasPendingGroupAdvance(gid))return;
                using(var group=vault.LoadMlsGroupSession(gid))
                    if(group is null||!OwnerGroupAdmission.MatchesRoster(group,chain,local))return;
                long cursor=0;
                for(int page=0;page<8;page++)
                {
                    var envelopes=await wire.PullMailboxAsync("/v1/owner/pull",local,cursor,32,ct).ConfigureAwait(false);
                    if(envelopes.Count==0)return;
                    var acks=new List<byte[]>();
                    foreach(var envelope in envelopes)
                    {
                        ct.ThrowIfCancellationRequested();
                        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        if(!view.Freshness.IsCurrentFor(chain,now))throw new CryptographicException("Owner authority expired.");
                        cursor=Math.Max(cursor,envelope.Sequence);
                        if(envelope.DeliveryId.Length!=16||envelope.Digest.Length!=48||envelope.Sequence<=0)
                            throw new InvalidDataException("Invalid owner relay envelope.");
                        var dedup=vault.ClassifyDelivery(envelope.DeliveryId,gid,envelope.Digest);
                        if(dedup!=DeliveryDedupStatus.New){acks.Add(envelope.DeliveryId);continue;}
                        vault.PurgeExpiredPreviousReceiveStates(Math.Max(now,view.Freshness.WitnessTimestamp),now);
                        using var loaded=vault.LoadMlsGroupSessionWithDigest(gid)??throw new InvalidOperationException("Owner group unavailable.");
                        var session=loaded.Session;
                        if(envelope.Ciphertext.Length is <1 or >MessagingEngine.MaxEnvelopeCiphertextBytes||
                            !CryptographicOperations.FixedTimeEquals(SHA384.HashData(envelope.Ciphertext),envelope.Digest)||
                            !PrivateMessage.TryPeekHeader(envelope.Ciphertext,out byte[] actualGroup,out ulong epoch,out ContentType contentType)||
                            !actualGroup.AsSpan().SequenceEqual(gid)||envelope.ExpiresAtUnixSeconds<=now)
                        {
                            vault.RecordQuarantinedEnvelope(envelope.DeliveryId,gid,envelope.Digest,envelope.Sequence,"invalid_owner_envelope",now);
                            acks.Add(envelope.DeliveryId);continue;
                        }
                        if(epoch>session.GroupContext.Epoch)continue;
                        if(epoch<session.GroupContext.Epoch)
                        {
                            vault.RecordQuarantinedEnvelope(envelope.DeliveryId,gid,envelope.Digest,envelope.Sequence,"old_owner_epoch",now);
                            acks.Add(envelope.DeliveryId);continue;
                        }
                        if(contentType!=ContentType.Application)
                        {
                            vault.RecordQuarantinedEnvelope(envelope.DeliveryId,gid,envelope.Digest,envelope.Sequence,"unordered_handshake",now);
                            acks.Add(envelope.DeliveryId);continue;
                        }
                        int maxAdditional=vault.GetRemainingSavedKeyBudget(gid,session);
                        var open=session.TryOpenPrivateMessageForReceive(envelope.Ciphertext,now:null,maxAdditional);
                        if(open.Status!=MlsOpenStatus.Opened)
                        {
                            if(open.Status==MlsOpenStatus.RatchetRejected && open.RatchetFailure is { } rf &&
                                rf.Kind is MlsRatchetFailureKind.ForwardSkipExceeded or MlsRatchetFailureKind.SkippedKeyBudgetExhausted)
                            {
                                bool isSkip=rf.Kind==MlsRatchetFailureKind.ForwardSkipExceeded;
                                uint toGen=rf.ReceivedGeneration>0?rf.ReceivedGeneration-1:0;
                                vault.RecordReceiveGap(gid,rf.Epoch,rf.SenderLeaf,
                                    isSkip?ReceiveGapKind.ForwardSkipExceeded:ReceiveGapKind.SkippedKeyBudgetExhausted,
                                    rf.ExpectedGeneration,toGen,(long)rf.ReceivedGeneration-rf.ExpectedGeneration,
                                    requiresRejoin:false,isAuthenticated:false,now);
                                continue;
                            }
                            if(open.Status==MlsOpenStatus.RatchetRejected && open.RatchetFailure is { Kind:MlsRatchetFailureKind.GenerationExhausted } exRf)
                            {
                                vault.RecordQuarantinedEnvelopeWithGap(envelope.DeliveryId,gid,envelope.Digest,envelope.Sequence,
                                    "generation_exhausted",exRf.Epoch,exRf.SenderLeaf,ReceiveGapKind.GenerationExhausted,
                                    exRf.ExpectedGeneration,exRf.ReceivedGeneration,1,requiresRejoin:false,isAuthenticated:false,now);
                                acks.Add(envelope.DeliveryId);continue;
                            }
                            string failStatus=open.RatchetFailure?.Kind==MlsRatchetFailureKind.ReplayOrConsumed?"replayed_mls":"invalid_owner_grant";
                            vault.RecordQuarantinedEnvelope(envelope.DeliveryId,gid,envelope.Digest,envelope.Sequence,failStatus,now);
                            acks.Add(envelope.DeliveryId);continue;
                        }
                        var opened=open.Content!;
                        var meta=open.Metadata;
                        byte[]? payload=opened.Content.ApplicationData,record=null;
                        SiblingMailboxGrant? grant=null;
                        AuthenticatedAppEvent? ownerEvent=null;
                        (byte[] Sender,string? EventId,int? Kind,string Reason)? unsupported=null;
                        byte[]? sender=null;
                        try
                        {
                            if(opened.Content.ContentType!=ContentType.Application||payload is null||
                                opened.Content.Sender.Type!=SenderType.Member||opened.Content.Sender.LeafIndex is not { } index||
                                session.Tree.GetLeaf(checked((int)index)) is not { } leaf||
                                !chain.IsAuthorizedMlsLeaf(leaf.SignatureKey,leaf.Credential.Identity))
                                throw new CryptographicException("Owner control requires an authenticated member message.");
                            sender=leaf.Credential.Identity;
                            var control=AuthenticatedAppEvent.DecodeForReceive(payload);
                            record=control.BinaryPayload;
                            bool attachment = control.Kind == ApplicationEventKind.FileAttachment;
                            bool matchesGroup = attachment
                                ? Convert.ToHexString(control.ConversationGroupId) == EncryptedVault.DeriveSavedConversationId(chain.AccountId)
                                : control.ConversationGroupId.AsSpan().SequenceEqual(gid);
                            if(!matchesGroup||
                                !control.AuthorAccountId.AsSpan().SequenceEqual(chain.AccountId)||
                                !control.AuthorDeviceId.AsSpan().SequenceEqual(leaf.Credential.Identity))
                                throw new CryptographicException("Invalid owner grant event.");
                            if(control.Kind is ApplicationEventKind.TextMessage or ApplicationEventKind.EditMessage or ApplicationEventKind.WithdrawMessage)
                            {
                                if(record is not null||control.ExpiresAtUnixSeconds is not null)
                                    throw new CryptographicException("Invalid saved message sync event.");
                                ownerEvent=control;
                            }
                            else if (attachment)
                            {
                                if (control.TargetEventId is not null || control.ExpiresAtUnixSeconds is not null)
                                    throw new CryptographicException("Invalid saved attachment.");
                                ownerEvent = control;
                            }
                            else if (control.Kind is ApplicationEventKind.ConversationPreference or ApplicationEventKind.ConversationRead)
                            {
                                EncryptedVault.ValidateConversationSync(control);
                                ownerEvent = control;
                            }
                            else if(control.Kind!=ApplicationEventKind.CapabilityRotation)
                            {
                                unsupported=(sender,control.EventId,(int)control.Kind,"unsupported_owner_event");
                            }
                            else
                            {
                                if(record is null||control.BodyText.Length!=0||
                                    control.TargetEventId is not null||control.ExpiresAtUnixSeconds is not null)
                                    throw new CryptographicException("Invalid owner grant event.");
                                grant=SiblingMailboxGrant.Verify(record,chain,local);
                                if(!grant.Issuer.AsSpan().SequenceEqual(leaf.Credential.Identity))
                                    throw new CryptographicException("Owner grant signer does not match MLS sender.");
                            }
                        }
                        catch(Exception ex) when(UntrustedInput.IsRejection(ex))
                        {
                            grant?.Dispose();grant=null;ownerEvent=null;
                            if(sender is null)
                                vault.RecordQuarantinedEnvelope(envelope.DeliveryId,gid,envelope.Digest,envelope.Sequence,"invalid_owner_grant",now);
                            else
                                unsupported=(sender,null,null,"invalid_owner_grant");
                        }
                        finally
                        {
                            if(payload is not null)CryptographicOperations.ZeroMemory(payload);
                            if(record is not null && ownerEvent is null)CryptographicOperations.ZeroMemory(record);
                        }
                        if(unsupported is { } unsup)
                        {
                            vault.CommitOwnerUnsupportedEvent(chain,view.Freshness,local,unsup.Sender,
                                envelope.DeliveryId,envelope.Digest,envelope.Sequence,unsup.EventId,unsup.Kind,
                                unsup.Reason,session,meta,DateTimeOffset.UtcNow.ToUnixTimeSeconds(),loaded.Token);
                        }
                        else if(ownerEvent is not null && sender is not null)
                        {
                            try
                            {
                                vault.CommitOwnerSyncEvent(chain,view.Freshness,local,sender,envelope,ownerEvent,session,
                                    DateTimeOffset.UtcNow.ToUnixTimeSeconds(),meta,loaded.Token);
                            }
                            finally
                            {
                                if (record is not null) CryptographicOperations.ZeroMemory(record);
                            }
                        }
                        else if(grant is not null)
                        {
                            using(grant)
                                vault.CommitOwnerGrant(chain,view.Freshness,local,envelope,grant,session,
                                    DateTimeOffset.UtcNow.ToUnixTimeSeconds(),meta,loaded.Token);
                        }
                        acks.Add(envelope.DeliveryId);
                    }
                    if(acks.Count>0)await wire.AckMailboxAsync("/v1/owner/ack",local,acks,ct).ConfigureAwait(false);
                }
                throw new InvalidOperationException("Owner inbox scan budget exceeded.");
            }
            finally{vault.MessagingGate.Release();}
        }
    }
}
