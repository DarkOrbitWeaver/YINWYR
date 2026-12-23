using System.Security.Cryptography;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Mls;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    // Lab candidate: service ordering resolves races, not malicious-server forks.
    // Independent epoch consistency and rollback qualification remain release gates.
    public Task<bool> RepairOwnerGroupAsync(CancellationToken ct=default)=>RunAsync(async token=>
    {
        RequireServiceSession();
        var own=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
        return await AdvanceOrderedGroupAsync(OwnerGroupAdmission.GroupId(own.Chain),own,null,true,token).ConfigureAwait(false);
    },ct);

    public Task<bool> RepairDirectGroupAsync(byte[] peerAccountId,CancellationToken ct=default)
    {
        byte[] peerId=peerAccountId.ToArray();
        return RunAsync(async token=>
        {
            RequireServiceSession();
            var own=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            var peer=await RefreshPeerDirectoryAsync(peerId,token).ConfigureAwait(false);
            EnsureContactProofs(own,peer);
            byte[] gid=PairingCeremony.DeriveCanonicalDirectGroupId(own.Chain.AccountId,peerId,
                own.Chain.RecoveryGeneration,peer.Chain.RecoveryGeneration);
            await DrainBeforeAdvanceAsync(gid,own,peer,token).ConfigureAwait(false);
            return await AdvanceOrderedGroupAsync(gid,own,peer,true,token).ConfigureAwait(false);
        },ct);
    }

    public Task<bool> ReconcileOwnerGroupAsync(CancellationToken ct=default)=>RunAsync(async token=>
    {
        RequireServiceSession();
        var own=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
        return await AdvanceOrderedGroupAsync(OwnerGroupAdmission.GroupId(own.Chain),own,null,false,token).ConfigureAwait(false);
    },ct);

    private async Task<int> DrainBeforeAdvanceAsync(byte[] gid,WitnessedDirectory own,WitnessedContact peer,CancellationToken ct)
    {
        // A staged commit reserves the parent. Never mutate its ratchet state.
        if(vault.HasPendingGroupAdvance(gid))return 0;
        EnsureContactProofs(own,peer);
        var result=await new MessagingEngine(vault,wire).DrainDirectEpochAsync(Convert.ToHexString(gid),gid,
            own.Chain,peer.Chain,own.Freshness,peer.Freshness,DateTimeOffset.UtcNow.ToUnixTimeSeconds(),ct).ConfigureAwait(false);
        if(result.ExhaustedScanBudget)
            throw new InvalidOperationException("Inbox backlog exceeds the safe epoch transition scan budget; retry after draining.");
        return result.ProcessedCount;
    }

    private async Task<int> ReconcileOrderedEpochsAsync(byte[] gid,WitnessedDirectory own,WitnessedContact peer,CancellationToken ct)
    {
        int processed=0;
        for(int i=0;i<8;i++)
        {
            processed+=await DrainBeforeAdvanceAsync(gid,own,peer,ct).ConfigureAwait(false);
            if(!await AdvanceOrderedGroupAsync(gid,own,peer,false,ct).ConfigureAwait(false))return processed;
        }
        throw new InvalidOperationException("Additional ordered epochs require reconciliation.");
    }

    private async Task<bool> AdvanceOrderedGroupAsync(byte[] gid,WitnessedDirectory own,WitnessedContact? peer,
        bool propose,CancellationToken ct)
    {
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if(!own.OwnDeviceActive||!own.Freshness.IsCurrentFor(own.Chain,now)||
            (peer is not null&&!peer.Freshness.IsCurrentFor(peer.Chain,now)))
            throw new CryptographicException("Current group authority required.");
        await vault.MessagingGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var parent=vault.LoadMlsGroupSession(gid);
            if(parent is null)
            {
                if(propose)throw new InvalidOperationException("Group has not been established.");
                return false;
            }
            var account=vault.LoadAccountState()??throw new InvalidOperationException("Account unavailable.");
            try
            {
                if(!own.Chain.AccountId.AsSpan().SequenceEqual(account.AccountId)||
                    !own.Chain.HeadDigest.AsSpan().SequenceEqual(account.ControlChainHeadDigest)||
                    !own.Chain.IsAuthorizedMlsLeaf(account.MlsSigningPublicKey,account.OwnDeviceId)||
                    parent.Tree.GetLeaf(checked((int)parent.OwnLeafIndex)) is not { } ownLeaf||
                    !ownLeaf.Credential.Identity.AsSpan().SequenceEqual(account.OwnDeviceId)||
                    !ownLeaf.SignatureKey.AsSpan().SequenceEqual(account.MlsSigningPublicKey))
                    throw new CryptographicException("Local group identity mismatch.");
                bool Authorized(MlsLeafNode leaf,uint _)=>own.Chain.IsAuthorizedMlsLeaf(leaf.SignatureKey,leaf.Credential.Identity)||
                    (peer?.Chain.IsAuthorizedMlsLeaf(leaf.SignatureKey,leaf.Credential.Identity)??false);
                bool ExactRoster(MlsGroupSession group)=>peer is null
                    ?OwnerGroupAdmission.MatchesRoster(group,own.Chain,account.OwnDeviceId)
                    :MessagingEngine.ValidateGroupMembershipAgainstRosters(group,own.Chain,peer.Chain,out _) &&
                     group.Tree.GetLeaf(checked((int)group.OwnLeafIndex)) is { } local &&
                     local.Credential.Identity.AsSpan().SequenceEqual(account.OwnDeviceId);

                using var slot=parent.DeriveOrderSlot();
                using var pending=vault.LoadPendingGroupAdvance(gid);
                if(pending is not null && (pending.ParentEpoch!=checked((long)parent.GroupContext.Epoch)||
                    !pending.ParentDigest.AsSpan().SequenceEqual(slot.ParentDigest)))
                    throw new CryptographicException("Pending group transition has a different parent.");
                OrderedCommit? winner;
                try { winner=await wire.ReadGroupOrderAsync(slot,ct).ConfigureAwait(false); }
                catch(GroupOrderingDisabledException) when(!propose && pending is null && parent.GroupContext.Epoch==1)
                {
                    // Ordering has never been used for this conversation (fresh
                    // epoch 1, nothing staged), so direct sends proceed without
                    // it. Once ordering has been on, a disabled route stays an
                    // honest error instead of looking like "no transition".
                    return false;
                }
                OrderedCommit? localCandidate=pending?.Candidate;
                MlsCommitResult? generated=null;
                bool generatedRemoval=false;
                try
                {
                    if(winner is null)
                    {
                        if(!propose)return false;
                        if(pending is not null)
                        {
                            if(!pending.OwnHead.AsSpan().SequenceEqual(own.Chain.HeadDigest)||
                                (peer is null?pending.PeerHead is not null:pending.PeerHead is null||
                                    !pending.PeerHead.AsSpan().SequenceEqual(peer.Chain.HeadDigest)))
                                throw new CryptographicException("Pending commit authority changed; reconcile before retrying.");
                        }
                        else
                        {
                            if(parent.HasPendingProposals)throw new InvalidOperationException("Unresolved MLS proposals.");
                            var expected=own.Chain.ActiveDevices.Concat(peer?.Chain.ActiveDevices??[])
                                .Select(d=>Convert.ToHexString(d.DeviceId)).ToHashSet(StringComparer.Ordinal);
                            if(expected.Count!=own.Chain.ActiveDevices.Count+(peer?.Chain.ActiveDevices.Count??0))
                                throw new CryptographicException("Ambiguous device identity.");
                            var seen=new HashSet<string>(StringComparer.Ordinal);
                            var proposals=new List<Proposal>();
                            for(int i=0;i<parent.Tree.LeafCount;i++)
                            {
                                if(parent.Tree.GetLeaf(i) is not { } leaf)continue;
                                string id=Convert.ToHexString(leaf.Credential.Identity);
                                if(!seen.Add(id))throw new CryptographicException("Duplicate MLS device.");
                                if(!Authorized(leaf,(uint)i))
                                {
                                    if(expected.Contains(id))throw new CryptographicException("Active device key changed.");
                                    proposals.Add(new Proposal(ProposalType.Remove,RemoveLeaf:checked((uint)i)));
                                }
                            }
                            if(!expected.IsSubsetOf(seen))
                                throw new InvalidOperationException("Missing devices require fresh MLS admission.");
                            generatedRemoval=proposals.Any(p=>p.Type==ProposalType.Remove);
                            generated=parent.CreateCommit(proposals,forcePath:true,nowUnixSeconds:checked((ulong)now),rosterValidator:Authorized);
                            if(!ExactRoster(generated.NextSession))throw new CryptographicException("Tentative group roster mismatch.");
                            localCandidate=OrderedCommit.Create(generated.CommitPrivateMessageBytes);
                            vault.StageGroupAdvance(parent,generated.NextSession,own.Chain,peer?.Chain,localCandidate);
                        }
                        now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        if(!own.Freshness.IsCurrentFor(own.Chain,now)||(peer is not null&&!peer.Freshness.IsCurrentFor(peer.Chain,now)))
                            throw new CryptographicException("Group authority expired before publication.");
                        ct.ThrowIfCancellationRequested();
                        try { winner=await wire.SubmitGroupOrderAsync(slot,localCandidate!,ct).ConfigureAwait(false); }
                        catch(GroupOrderingDisabledException ex)
                        {
                            throw new InvalidOperationException("Group ordering is not enabled on the service, so this conversation transition cannot be published.",ex);
                        }
                    }
                    MlsGroupSession? next=null;
                    var addedReferences=new List<byte[]>();
                    bool containsRemoval=false;
                    try
                    {
                        if(localCandidate is not null&&localCandidate.Matches(winner))
                        {
                            containsRemoval=generated is not null && generatedRemoval;
                            next=generated is not null?generated.NextSession:MlsGroupSession.ImportSnapshot(pending!.NextSnapshot);
                        }
                        else
                        {
                            var open=parent.TryOpenPrivateMessageForReceive(winner.Bytes,now:null,maxAdditionalSkippedKeys:null);
                            if(open.Status!=MlsOpenStatus.Opened)
                            {
                                if(open.Status==MlsOpenStatus.RatchetRejected && open.RatchetFailure is { } rf &&
                                    rf.Kind is MlsRatchetFailureKind.ForwardSkipExceeded or
                                        MlsRatchetFailureKind.GenerationExhausted or
                                        MlsRatchetFailureKind.SkippedKeyBudgetExhausted)
                                {
                                    uint toGen=rf.ReceivedGeneration>rf.ExpectedGeneration?rf.ReceivedGeneration-1:rf.ReceivedGeneration;
                                    long missing=Math.Max(1,(long)rf.ReceivedGeneration-rf.ExpectedGeneration);
                                    vault.RecordReceiveGap(gid,rf.Epoch,rf.SenderLeaf,ReceiveGapKind.HandshakeGap,
                                        rf.ExpectedGeneration,toGen,missing,requiresRejoin:false,isAuthenticated:false,
                                        DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                                }
                                throw new CryptographicException(open.ErrorMessage??"Ordered MLS commit could not be opened.");
                            }
                            var opened=open.Content!;
                            if(opened.Content.ContentType!=ContentType.Commit||opened.Content.Commit is not { Path:not null } commit||
                                opened.Content.Sender.Type!=SenderType.Member||
                                commit.Proposals.Any(p=>p.IsReference||p.Proposal is null||
                                    (p.Proposal.Type!=ProposalType.Remove && p.Proposal.Type!=ProposalType.Add)) ||
                                commit.Proposals.Count(p=>p.Proposal?.Type==ProposalType.Add)>1)
                                throw new CryptographicException("Unsupported ordered MLS transition.");
                            uint sender=opened.Content.Sender.LeafIndex!.Value;
                            if(parent.Tree.GetLeaf(checked((int)sender)) is not { } member||!Authorized(member,sender))
                                throw new CryptographicException("Ordered commit sender is no longer authorized.");
                            containsRemoval=commit.Proposals.Any(p=>p.Proposal?.Type==ProposalType.Remove);
                            foreach(var entry in commit.Proposals)
                                if(entry.Proposal?.AddKeyPackage is { } package)
                                    addedReferences.Add(package.Reference(MlsCipherSuite.PqHybrid0x0020));
                            next=parent.ProcessCommit(opened,nowUnixSeconds:checked((ulong)now),rosterValidator:Authorized);
                        }
                        if(!ExactRoster(next))throw new CryptographicException("Ordered group roster mismatch.");
                        ct.ThrowIfCancellationRequested();
                        vault.CommitOrderedAdvance(parent,next,own.Chain,peer?.Chain,winner,own.Freshness,peer?.Freshness,
                            DateTimeOffset.UtcNow.ToUnixTimeSeconds(),addedReferences,
                            allowPreviousReceiveRetention:peer is not null && !containsRemoval);
                        return true;
                    }
                    finally{if(next is not null&&!ReferenceEquals(next,generated?.NextSession))next.Dispose();}
                }
                finally{generated?.Dispose();}
            }
            finally{ClearAccountSecrets(account);}
        }
        finally{vault.MessagingGate.Release();}
    }
}
