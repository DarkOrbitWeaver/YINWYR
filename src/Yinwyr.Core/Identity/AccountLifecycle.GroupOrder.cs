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

    private async Task<int> DrainBeforeAdvanceAsync(byte[] gid,WitnessedDirectory own,WitnessedContact peer,CancellationToken ct)
    {
        // A staged commit reserves the parent. Never mutate its ratchet state.
        if(vault.HasPendingGroupAdvance(gid))return 0;
        EnsureContactProofs(own,peer);
        var result=await AttachEngineCallbacks(new MessagingEngine(vault,wire)).DrainDirectEpochAsync(Convert.ToHexString(gid),gid,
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

    // Rotate direct conversation epoch keys after sustained activity so a past
    // transient memory exposure heals without waiting for a device change.
    private async Task TryRotateDirectGroupForPcsAsync(byte[] gid, WitnessedDirectory own, WitnessedContact peer, CancellationToken ct)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (vault.HasPendingGroupAdvance(gid) || !vault.ShouldRotateGroupForPcs(gid, now))
            return;
        try
        {
            await DrainBeforeAdvanceAsync(gid, own, peer, ct).ConfigureAwait(false);
            await AdvanceOrderedGroupAsync(gid, own, peer, propose: true, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is GroupOrderingDisabledException or ServiceBusyException or HttpRequestException or IOException)
        {
            // Keep message sends working if the ordering route is unavailable; the next send retries.
        }
        catch (InvalidOperationException ex) when (
            ex.Message.Contains("Group ordering is not enabled", StringComparison.Ordinal) ||
            ex.Message.Contains("Missing devices require fresh MLS admission", StringComparison.Ordinal) ||
            ex.Message.Contains("Unresolved MLS proposals", StringComparison.Ordinal))
        {
        }
    }

    private static void RequireLocalMember(WitnessedDirectory own, StoredAccountState account, MlsGroupSession parent)
    {
        if (!own.Chain.AccountId.AsSpan().SequenceEqual(account.AccountId) ||
            !own.Chain.HeadDigest.AsSpan().SequenceEqual(account.ControlChainHeadDigest) ||
            !own.Chain.IsAuthorizedMlsLeaf(account.MlsSigningPublicKey, account.OwnDeviceId) ||
            parent.Tree.GetLeaf(checked((int)parent.OwnLeafIndex)) is not { } ownLeaf ||
            !ownLeaf.Credential.Identity.AsSpan().SequenceEqual(account.OwnDeviceId) ||
            !ownLeaf.SignatureKey.AsSpan().SequenceEqual(account.MlsSigningPublicKey))
            throw new CryptographicException("Local group identity mismatch.");
    }

    private async Task<HashSet<string>> CheckDirectOrdersAsync(WitnessedDirectory own, List<DirectInbox> ready, CancellationToken ct)
    {
        var slots = new List<GroupOrderSlot>(ready.Count);
        try
        {
            await vault.MessagingGate.WaitAsync(ct).ConfigureAwait(false);
            StoredAccountState? account = null;
            try
            {
                account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account unavailable.");
                foreach (var inbox in ready)
                {
                    ct.ThrowIfCancellationRequested();
                    EnsureContactProofs(own, inbox.Peer);
                    using var group = vault.LoadMlsGroupSession(inbox.GroupId);
                    if (group is null) continue;
                    RequireLocalMember(own, account, group);
                    slots.Add(group.DeriveOrderSlot());
                }
            }
            finally
            {
                if (account is not null) ClearAccountSecrets(account);
                vault.MessagingGate.Release();
            }

            var empty = new HashSet<string>(StringComparer.Ordinal);
            if (slots.Count == 0) return empty;
            byte[] flags = await wire.CheckGroupOrdersAsync(slots, ct).ConfigureAwait(false);
            for (int i = 0; i < slots.Count; i++)
                if (flags[i] == 0) empty.Add(Convert.ToHexString(slots[i].ParentDigest));
            return empty;
        }
        finally { foreach (var slot in slots) slot.Dispose(); }
    }

    private enum OrderResult { Unchanged, NeedsDrain, Advanced }

    private async Task<bool> AdvanceOrderedGroupAsync(byte[] gid, WitnessedDirectory own, WitnessedContact? peer,
        bool propose, CancellationToken ct) =>
        await ResolveOrderAsync(gid, own, peer, propose, ct).ConfigureAwait(false) == OrderResult.Advanced;

    private async Task<OrderResult> ResolveOrderAsync(byte[] gid, WitnessedDirectory own, WitnessedContact? peer,
        bool propose, CancellationToken ct, HashSet<string>? emptyParents = null)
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
                return OrderResult.Unchanged;
            }
            var account=vault.LoadAccountState()??throw new InvalidOperationException("Account unavailable.");
            try
            {
                RequireLocalMember(own, account, parent);
                bool Authorized(MlsLeafNode leaf,uint _)=>own.Chain.IsAuthorizedMlsLeaf(leaf.SignatureKey,leaf.Credential.Identity)||
                    (peer?.Chain.IsAuthorizedMlsLeaf(leaf.SignatureKey,leaf.Credential.Identity)??false);
                // A device that was away takes every step in order, and a step can hold devices that were removed since.
                bool PastOrPresent(MlsLeafNode leaf,uint _)=>own.Chain.IsPastOrPresentMlsLeaf(leaf.SignatureKey,leaf.Credential.Identity)||
                    (peer?.Chain.IsPastOrPresentMlsLeaf(leaf.SignatureKey,leaf.Credential.Identity)??false);
                bool ExactRoster(MlsGroupSession group)=>peer is null
                    ?OwnerGroupAdmission.MatchesRoster(group,own.Chain,account.OwnDeviceId)
                    :MessagingEngine.ValidateGroupMembershipAgainstRosters(group,own.Chain,peer.Chain,out _) &&
                     group.Tree.GetLeaf(checked((int)group.OwnLeafIndex)) is { } local &&
                     local.Credential.Identity.AsSpan().SequenceEqual(account.OwnDeviceId);

                var expected=own.Chain.ActiveDevices.Concat(peer?.Chain.ActiveDevices??[])
                    .Select(d=>Convert.ToHexString(d.DeviceId)).ToHashSet(StringComparer.Ordinal);

                using var slot=parent.DeriveOrderSlot();
                using var pending=vault.LoadPendingGroupAdvance(gid);
                if(pending is not null && (pending.ParentEpoch!=checked((long)parent.GroupContext.Epoch)||
                    !pending.ParentDigest.AsSpan().SequenceEqual(slot.ParentDigest)))
                    throw new CryptographicException("Pending group transition has a different parent.");
                OrderedCommit? winner;
                try
                {
                    if (emptyParents is null) winner = await wire.ReadGroupOrderAsync(slot,ct).ConfigureAwait(false);
                    else if (emptyParents.Contains(Convert.ToHexString(slot.ParentDigest))) winner = null;
                    else return OrderResult.NeedsDrain;
                }
                catch(GroupOrderingDisabledException) when(!propose && pending is null && parent.GroupContext.Epoch==1)
                {
                    // Ordering has never been used for this conversation (fresh
                    // epoch 1, nothing staged), so direct sends proceed without
                    // it. Once ordering has been on, a disabled route stays an
                    // honest error instead of looking like "no transition".
                    return OrderResult.Unchanged;
                }
                OrderedCommit? localCandidate=pending?.Candidate;
                MlsCommitResult? generated=null;
                try
                {
                    if(winner is null)
                    {
                        // Nothing can be sent while a removed device is in the group, so either side takes it out as soon
                        // as it notices. A staged commit is offered again, because the answer to it may have been lost.
                        var (proposals,staying)=SplitLeaves(parent,Authorized);
                        if(!propose && pending is null && (proposals.Count==0||!staying.SetEquals(expected)))return OrderResult.Unchanged;
                        if (emptyParents is not null) return OrderResult.NeedsDrain;
                        // The device list may have changed since; the next step then corrects this one.
                        if(pending is null)
                        {
                            if(parent.HasPendingProposals)throw new InvalidOperationException("Unresolved MLS proposals.");
                            if(expected.Count!=own.Chain.ActiveDevices.Count+(peer?.Chain.ActiveDevices.Count??0))
                                throw new CryptographicException("Ambiguous device identity.");
                            if(!staying.SetEquals(expected))
                                throw new InvalidOperationException("Missing devices require fresh MLS admission.");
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
                    try
                    {
                        if(localCandidate is not null&&localCandidate.Matches(winner))
                            next=generated is not null?generated.NextSession:MlsGroupSession.ImportSnapshot(pending!.NextSnapshot);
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
                            if(parent.Tree.GetLeaf(checked((int)sender)) is not { } member||!PastOrPresent(member,sender))
                                throw new CryptographicException("Ordered commit sender does not belong to this group.");
                            foreach(var entry in commit.Proposals)
                                if(entry.Proposal?.AddKeyPackage is { } package)
                                    addedReferences.Add(package.Reference(MlsCipherSuite.PqHybrid0x0020));
                            next=parent.ProcessCommit(opened,nowUnixSeconds:checked((ulong)now),rosterValidator:PastOrPresent);
                        }
                        ct.ThrowIfCancellationRequested();
                        vault.CommitOrderedAdvance(parent,next,own.Chain,peer?.Chain,winner,own.Freshness,peer?.Freshness,
                            DateTimeOffset.UtcNow.ToUnixTimeSeconds(),addedReferences,
                            allowPreviousReceiveRetention:peer is not null &&
                                Enumerable.Range(0,parent.Tree.LeafCount).Select(parent.Tree.GetLeaf).All(leaf=>
                                    leaf is null || next.TryFindLeafForDevice(leaf.Credential.Identity,out uint _)));
                        return OrderResult.Advanced;
                    }
                    finally{if(next is not null&&!ReferenceEquals(next,generated?.NextSession))next.Dispose();}
                }
                finally{generated?.Dispose();}
            }
            finally{ClearAccountSecrets(account);}
        }
        finally{vault.MessagingGate.Release();}
    }

    // A removal for every device that no longer belongs in the group, and the devices that stay.
    private static (List<Proposal> Removals,HashSet<string> Staying) SplitLeaves(MlsGroupSession group,
        Func<MlsLeafNode,uint,bool> authorized)
    {
        var removals=new List<Proposal>();
        var staying=new HashSet<string>(StringComparer.Ordinal);
        for(uint i=0;i<group.Tree.LeafCount;i++)
        {
            if(group.Tree.GetLeaf(checked((int)i)) is not { } leaf)continue;
            if(!authorized(leaf,i))removals.Add(new Proposal(ProposalType.Remove,RemoveLeaf:i));
            else if(!staying.Add(Convert.ToHexString(leaf.Credential.Identity)))
                throw new CryptographicException("Duplicate MLS device.");
        }
        return (removals,staying);
    }
}
