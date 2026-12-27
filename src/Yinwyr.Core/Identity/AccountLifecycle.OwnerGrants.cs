using System.Security.Cryptography;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Mls;
using Yinwyr.Core.Storage;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    // Runs during an explicit workspace synchronization. No separate recovery
    // or contact identity is inferred from membership in the owner's group.
    public Task<bool> SynchronizeSiblingGrantsAsync(CancellationToken ct=default)=>RunAsync(async token=>
    {
        RequireServiceSession();
        var view=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
        return await SynchronizeSiblingGrantsCoreAsync(view,token).ConfigureAwait(false);
    },ct);

    private async Task<bool> SynchronizeSiblingGrantsCoreAsync(WitnessedDirectory view,CancellationToken ct)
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
            await DrainOwnerGrantsAsync(view,gid,local,ct).ConfigureAwait(false);
            if(!await AdvanceOrderedGroupAsync(gid,view,null,false,ct).ConfigureAwait(false))
            {reconciled=true;break;}
        }
        if(!reconciled)throw new InvalidOperationException("Additional owner epochs require reconciliation.");
        await vault.MessagingGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using(var group=vault.LoadMlsGroupSession(gid))
                if(group is null || vault.HasPendingGroupAdvance(gid)||
                    !OwnerGroupAdmission.MatchesRoster(group,chain,local))return false;
            bool complete=true;
            foreach(var device in chain.ActiveDevices.Where(d=>!d.DeviceId.AsSpan().SequenceEqual(local)))
            {
                now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if(!view.Freshness.IsCurrentFor(chain,now))throw new CryptographicException("Owner authority expired.");
                byte[] signed=await IssueSiblingGrantCoreAsync(view,device.DeviceId,ct).ConfigureAwait(false);
                try
                {
                    using var grant=SiblingMailboxGrant.Verify(signed,chain,device.DeviceId);
                    using var group=vault.LoadMlsGroupSession(gid)??throw new InvalidOperationException("Owner group unavailable.");
                    var envelope=vault.LoadOwnerGrantEnvelope(device.DeviceId);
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
            bool savedSynced = await FlushOwnerSavedOutboxAsync(view, gid, local, ct).ConfigureAwait(false);
            return complete && savedSynced;
        }
        finally{vault.MessagingGate.Release();}
    }

    private async Task<bool> FlushOwnerSavedOutboxAsync(WitnessedDirectory view, byte[] gid, byte[] local, CancellationToken ct)
    {
        var chain = view.Chain;
        var activeOther = chain.ActiveDevices
            .Where(d => !d.DeviceId.AsSpan().SequenceEqual(local))
            .Select(d => d.DeviceId)
            .ToArray();
        if (activeOther.Length == 0) return true;

        var pending = vault.LoadPendingSavedSyncRows();
        if (pending.Count == 0) return true;

        bool complete = true;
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

            if (deliveryId is null || sealedBytes is null || digest is null || expiresAt <= now)
            {
                using var group = vault.LoadMlsGroupSession(gid);
                if (group is null || vault.HasPendingGroupAdvance(gid) || !OwnerGroupAdmission.MatchesRoster(group, chain, local))
                    return false;
                var appEvent = new AuthenticatedAppEvent(
                    row.EventId, gid, chain.AccountId, local, row.LogicalSequence, row.Kind,
                    row.BodyText, row.TargetEventId, row.CreatedAt, null, null);
                byte[] encoded = appEvent.Encode();
                try { sealedBytes = group.SealBucketedApplicationMessage(encoded); }
                finally { CryptographicOperations.ZeroMemory(encoded); }
                deliveryId = RandomNumberGenerator.GetBytes(16);
                digest = SHA384.HashData(sealedBytes);
                expiresAt = checked(now + 7 * 24 * 3600);
                ct.ThrowIfCancellationRequested();
                vault.StageSavedSyncEnvelope(chain, view.Freshness, local, row, deliveryId, sealedBytes, digest, expiresAt, group, now);
            }

            if (!view.Freshness.IsCurrentFor(chain, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
                throw new CryptographicException("Owner authority expired before saved sync.");
            var result = await wire.PutOwnerEnvelopeAsync(row.TargetDeviceId, deliveryId, sealedBytes, digest, expiresAt, ct).ConfigureAwait(false);
            if (result.IsConflict) throw new CryptographicException("Saved sync delivery conflict.");
            if (result.Accepted)
                vault.ConfirmSavedSyncEnvelope(row.EventId, row.TargetDeviceId, deliveryId, digest, activeOther);
            else
                complete = false;
        }
        return complete;
    }

    private async Task DrainOwnerGrantsAsync(WitnessedDirectory view,byte[] gid,byte[] local,CancellationToken ct)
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
                    AuthenticatedAppEvent? savedEvent=null;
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
                        if(!control.ConversationGroupId.AsSpan().SequenceEqual(gid)||
                            !control.AuthorAccountId.AsSpan().SequenceEqual(chain.AccountId)||
                            !control.AuthorDeviceId.AsSpan().SequenceEqual(leaf.Credential.Identity))
                            throw new CryptographicException("Invalid owner grant event.");
                        if(control.Kind is ApplicationEventKind.TextMessage or ApplicationEventKind.EditMessage or ApplicationEventKind.WithdrawMessage)
                        {
                            if(record is not null||control.ExpiresAtUnixSeconds is not null)
                                throw new CryptographicException("Invalid saved message sync event.");
                            savedEvent=control;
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
                        grant?.Dispose();grant=null;savedEvent=null;
                        if(sender is null)
                            vault.RecordQuarantinedEnvelope(envelope.DeliveryId,gid,envelope.Digest,envelope.Sequence,"invalid_owner_grant",now);
                        else
                            unsupported=(sender,null,null,"invalid_owner_grant");
                    }
                    finally
                    {
                        if(payload is not null)CryptographicOperations.ZeroMemory(payload);
                        if(record is not null)CryptographicOperations.ZeroMemory(record);
                    }
                    if(unsupported is { } unsup)
                    {
                        vault.CommitOwnerUnsupportedEvent(chain,view.Freshness,local,unsup.Sender,
                            envelope.DeliveryId,envelope.Digest,envelope.Sequence,unsup.EventId,unsup.Kind,
                            unsup.Reason,session,meta,DateTimeOffset.UtcNow.ToUnixTimeSeconds(),loaded.Token);
                    }
                    else if(savedEvent is not null && sender is not null)
                    {
                        vault.CommitOwnerSavedEvent(chain,view.Freshness,local,sender,envelope,savedEvent,session,
                            DateTimeOffset.UtcNow.ToUnixTimeSeconds(),meta,loaded.Token);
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
