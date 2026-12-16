using System.Security.Cryptography;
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
                byte[] signed=await IssueSiblingGrantCoreAsync(view,device.DeviceId,false,ct).ConfigureAwait(false);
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
            return complete;
        }
        finally{vault.MessagingGate.Release();}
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
                    using var session=vault.LoadMlsGroupSession(gid)??throw new InvalidOperationException("Owner group unavailable.");
                    if(!SHA384.HashData(envelope.Ciphertext).AsSpan().SequenceEqual(envelope.Digest)||
                        !PrivateMessage.TryPeekGroupId(envelope.Ciphertext,out byte[] actualGroup,out ulong epoch)||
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
                    byte[]? payload=null,record=null;
                    SiblingMailboxGrant? grant=null;
                    try
                    {
                        var opened=session.OpenPrivateMessage(envelope.Ciphertext);
                        payload=opened.Content.ApplicationData;
                        if(opened.Content.ContentType!=ContentType.Application||payload is null||
                            opened.Content.Sender.Type!=SenderType.Member||opened.Content.Sender.LeafIndex is not { } index||
                            session.Tree.GetLeaf(checked((int)index)) is not { } leaf)
                            throw new CryptographicException("Owner control requires an authenticated member message.");
                        var control=AuthenticatedAppEvent.Decode(payload);
                        record=control.BinaryPayload;
                        if(control.Kind!=ApplicationEventKind.CapabilityRotation||record is null||control.BodyText.Length!=0||
                            control.TargetEventId is not null||control.ExpiresAtUnixSeconds is not null||
                            !control.ConversationGroupId.AsSpan().SequenceEqual(gid)||
                            !control.AuthorAccountId.AsSpan().SequenceEqual(chain.AccountId)||
                            !control.AuthorDeviceId.AsSpan().SequenceEqual(leaf.Credential.Identity)||
                            !chain.IsAuthorizedMlsLeaf(leaf.SignatureKey,leaf.Credential.Identity))
                            throw new CryptographicException("Invalid owner grant event.");
                        grant=SiblingMailboxGrant.Verify(record,chain,local);
                        if(!grant.Issuer.AsSpan().SequenceEqual(leaf.Credential.Identity))
                            throw new CryptographicException("Owner grant signer does not match MLS sender.");

                    }
                    catch(Exception ex) when(ex is CryptographicException or InvalidDataException)
                    {
                        grant?.Dispose();grant=null;
                        vault.RecordQuarantinedEnvelope(envelope.DeliveryId,gid,envelope.Digest,envelope.Sequence,"invalid_owner_grant",now);
                    }
                    finally
                    {
                        if(payload is not null)CryptographicOperations.ZeroMemory(payload);
                        if(record is not null)CryptographicOperations.ZeroMemory(record);
                    }
                    if(grant is not null)
                    {
                        using(grant)
                            vault.CommitOwnerGrant(chain,view.Freshness,local,envelope,grant,session,
                                DateTimeOffset.UtcNow.ToUnixTimeSeconds());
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
