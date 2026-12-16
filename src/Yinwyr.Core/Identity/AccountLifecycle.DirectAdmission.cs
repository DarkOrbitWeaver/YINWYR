using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Mls;
using Yinwyr.Core.Storage;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    public Task<byte[]> CreateDirectDeviceRequestAsync(byte[] peerAccountId,byte[] committerDeviceId,CancellationToken ct=default)
    {
        byte[] peerId=peerAccountId.ToArray(),committer=committerDeviceId.ToArray();
        return RunAsync(async token=>
        {
            RequireServiceSession();
            var own=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            var peer=await RefreshPeerDirectoryAsync(peerId,token).ConfigureAwait(false);
            EnsureContactProofs(own,peer);
            byte[] gid=PairingCeremony.DeriveCanonicalDirectGroupId(own.Chain.AccountId,peerId,
                own.Chain.RecoveryGeneration,peer.Chain.RecoveryGeneration);
            using(var group=vault.LoadMlsGroupSession(gid))
                if(group is not null)throw new InvalidOperationException("This installation already has the conversation.");
            var account=vault.LoadAccountState()??throw new InvalidOperationException("Account unavailable.");
            try
            {
                if(committer.Length!=16 || account.OwnDeviceId.AsSpan().SequenceEqual(committer) ||
                    !own.Chain.ActiveDevices.Any(d=>d.DeviceId.AsSpan().SequenceEqual(committer)))
                    throw new CryptographicException("Choose another active device of this account.");
                long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                using var prior=vault.LoadDirectSetup(peerId);
                if(prior is not null)
                {
                    if(prior.Completed)throw new InvalidOperationException("Conversation already admitted.");
                    var parsed=DirectConversationHandshake.VerifyDeviceRequest(prior.Request,serviceOrigin,own.Chain,peer.Chain,now);
                    if(!parsed.Committer.AsSpan().SequenceEqual(committer)||!parsed.DeviceId.AsSpan().SequenceEqual(account.OwnDeviceId))
                        throw new CryptographicException("An existing request names a different device.");
                    return prior.Request;
                }
                long expiry=checked(now+DirectConversationHandshake.RequestLifetimeSeconds);
                using var package=MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020,
                    MlsCredential.Basic(account.OwnDeviceId),account.MlsSigningPrivateSeed,account.MlsSigningPublicKey,
                    checked((ulong)now),checked((ulong)expiry));
                byte[] request=DirectConversationHandshake.CreateDeviceRequest(serviceOrigin,own.Chain,peer.Chain,
                    account.OwnDeviceId,committer,account.MlsSigningPrivateSeed,package,expiry);
                DirectConversationHandshake.VerifyDeviceRequest(request,serviceOrigin,own.Chain,peer.Chain,now);
                EnsureContactProofs(own,peer);
                token.ThrowIfCancellationRequested();
                vault.StageDirectRequest(peerId,request,package);
                return request;
            }
            finally{ClearAccountSecrets(account);}
        },ct);
    }

    // The user explicitly confirms a request from another installation of this
    // account. That installation independently pins the contact before joining.
    public Task<byte[]> AcceptDirectDeviceRequestAsync(byte[] peerAccountId,byte[] exactRequest,CancellationToken ct=default)
    {
        byte[] peerId=peerAccountId.ToArray(),request=exactRequest.ToArray();
        return RunAsync(async token=>
        {
            RequireServiceSession();
            var own=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            var peer=await RefreshPeerDirectoryAsync(peerId,token).ConfigureAwait(false);
            EnsureContactProofs(own,peer);
            byte[] gid=PairingCeremony.DeriveCanonicalDirectGroupId(own.Chain.AccountId,peerId,
                own.Chain.RecoveryGeneration,peer.Chain.RecoveryGeneration);
            byte[] digest=SHA384.HashData(request);
            var admission=DirectConversationHandshake.VerifyDeviceRequest(request,serviceOrigin,own.Chain,peer.Chain,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            var account=vault.LoadAccountState()??throw new InvalidOperationException("Account unavailable.");
            try
            {
                if(!admission.Committer.AsSpan().SequenceEqual(account.OwnDeviceId))
                    throw new CryptographicException("Request is addressed to another installation.");
                var package=MlsKeyPackage.DecodeMlsMessage(admission.Package);
                byte[] reference=package.Reference(MlsCipherSuite.PqHybrid0x0020);
                bool Authorized(MlsLeafNode leaf,uint _)=>own.Chain.IsAuthorizedMlsLeaf(leaf.SignatureKey,leaf.Credential.Identity)||
                    peer.Chain.IsAuthorizedMlsLeaf(leaf.SignatureKey,leaf.Credential.Identity);

                await vault.MessagingGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    using var parent=vault.LoadMlsGroupSession(gid)??throw new InvalidOperationException("Established conversation unavailable.");
                    var prior=vault.LoadOrderedWelcome(gid,digest);
                    if(prior is {Committed:true})
                    {
                        if(!DirectConversationHandshake.VerifyDeviceWelcome(prior.Record,serviceOrigin,own.Chain,peer.Chain,
                            request,account.OwnDeviceId).Matches(parent) ||
                            !MessagingEngine.ValidateGroupMembershipAgainstRosters(parent,own.Chain,peer.Chain,out _))
                            throw new CryptographicException("Committed conversation Welcome is no longer current.");
                        return prior.Record;
                    }
                    using var pending=vault.LoadPendingGroupAdvance(gid);
                    if(prior is not null)
                    {
                        if(pending is null)throw new InvalidDataException("Pending admission has no staged Commit.");
                        DirectConversationHandshake.VerifyDeviceWelcome(prior.Record,serviceOrigin,own.Chain,peer.Chain,request,account.OwnDeviceId);
                    }
                    else
                    {
                        if(pending is not null || parent.HasPendingProposals)
                            throw new InvalidOperationException("Reconcile the pending transition before admission.");
                        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        var expected=own.Chain.ActiveDevices.Concat(peer.Chain.ActiveDevices)
                            .Select(d=>Convert.ToHexString(d.DeviceId)).ToHashSet(StringComparer.Ordinal);
                        if(expected.Count!=own.Chain.ActiveDevices.Count+peer.Chain.ActiveDevices.Count)
                            throw new CryptographicException("Ambiguous device identity.");
                        expected.Remove(Convert.ToHexString(admission.DeviceId));
                        var seen=new HashSet<string>(StringComparer.Ordinal);
                        for(int i=0;i<parent.Tree.LeafCount;i++)
                            if(parent.Tree.GetLeaf(i) is { } leaf &&
                                (!Authorized(leaf,(uint)i)||!seen.Add(Convert.ToHexString(leaf.Credential.Identity))))
                                throw new CryptographicException("Remove revoked or duplicate leaves before admission.");
                        if(!seen.SetEquals(expected) ||
                            parent.Tree.GetLeaf(checked((int)parent.OwnLeafIndex)) is not { } local ||
                            !local.Credential.Identity.AsSpan().SequenceEqual(account.OwnDeviceId))
                            throw new CryptographicException("Conversation roster does not match existing active devices.");
                        using var commit=parent.CreateCommit([new Proposal(ProposalType.Add,AddKeyPackage:package)],
                            forcePath:true,nowUnixSeconds:checked((ulong)now),rosterValidator:Authorized);
                        if(!MessagingEngine.ValidateGroupMembershipAgainstRosters(commit.NextSession,own.Chain,peer.Chain,out _))
                            throw new CryptographicException("Tentative conversation roster mismatch.");
                        byte[] response=DirectConversationHandshake.CreateDeviceWelcome(serviceOrigin,own.Chain,peer.Chain,
                            account.OwnDeviceId,account.MlsSigningPrivateSeed,request,
                            commit.WelcomeBytes??throw new CryptographicException("Conversation Welcome missing."),commit.NextSession);
                        EnsureContactProofs(own,peer);
                        token.ThrowIfCancellationRequested();
                        vault.StageGroupAdvance(parent,commit.NextSession,own.Chain,peer.Chain,
                            OrderedCommit.Create(commit.CommitPrivateMessageBytes),new OrderedGroupWelcome(digest,reference,response));
                    }
                }
                finally{vault.MessagingGate.Release();}

                await AdvanceOrderedGroupAsync(gid,own,peer,true,token).ConfigureAwait(false);
                var confirmed=vault.LoadOrderedWelcome(gid,digest);
                using var next=vault.LoadMlsGroupSession(gid);
                EnsureContactProofs(own,peer);
                if(confirmed is not {Committed:true} || next is null ||
                    !DirectConversationHandshake.VerifyDeviceWelcome(confirmed.Record,serviceOrigin,own.Chain,peer.Chain,
                        request,account.OwnDeviceId).Matches(next) ||
                    !MessagingEngine.ValidateGroupMembershipAgainstRosters(next,own.Chain,peer.Chain,out _))
                    throw new CryptographicException("Conversation addition did not win the ordered transition.");
                return confirmed.Record;
            }
            finally{ClearAccountSecrets(account);}
        },ct);
    }

    public Task<bool> CompleteDirectDeviceAdmissionAsync(byte[] peerAccountId,byte[] signedWelcome,CancellationToken ct=default)
    {
        byte[] peerId=peerAccountId.ToArray(),response=signedWelcome.ToArray();
        return RunAsync(async token=>
        {
            RequireServiceSession();
            var own=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            var peer=await RefreshPeerDirectoryAsync(peerId,token).ConfigureAwait(false);
            EnsureContactProofs(own,peer);
            using var pending=vault.LoadDirectSetup(peerId)??throw new InvalidOperationException("No pending conversation device request.");
            long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var request=DirectConversationHandshake.VerifyDeviceRequest(pending.Request,serviceOrigin,own.Chain,peer.Chain,now);
            var verified=DirectConversationHandshake.VerifyDeviceWelcome(response,serviceOrigin,own.Chain,peer.Chain,pending.Request,request.Committer);
            byte[] gid=PairingCeremony.DeriveCanonicalDirectGroupId(own.Chain.AccountId,peerId,
                own.Chain.RecoveryGeneration,peer.Chain.RecoveryGeneration);
            var account=vault.LoadAccountState()??throw new InvalidOperationException("Account unavailable.");
            try
            {
                if(!request.DeviceId.AsSpan().SequenceEqual(account.OwnDeviceId))
                    throw new CryptographicException("Request does not belong to this installation.");
                if(pending.Completed)
                {
                    using var stored=vault.LoadMlsGroupSession(gid);
                    if(pending.Response is null || !pending.Response.AsSpan().SequenceEqual(response) ||
                        stored is null || !verified.Matches(stored) ||
                        !MessagingEngine.ValidateGroupMembershipAgainstRosters(stored,own.Chain,peer.Chain,out _))
                        throw new CryptographicException("Conversation admission changed.");
                    return true;
                }
                var kp=MlsKeyPackage.DecodeMlsMessage(request.Package);
                using var bundle=new MlsKeyPackageBundle(kp,kp.Reference(MlsCipherSuite.PqHybrid0x0020),
                    pending.InitPrivate?.ToArray()??throw new InvalidDataException("Pending init key missing."),
                    pending.LeafPrivate?.ToArray()??throw new InvalidDataException("Pending leaf key missing."),
                    account.MlsSigningPrivateSeed.ToArray());
                using var joined=MlsGroupSession.JoinFromWelcome(verified.Welcome,bundle,nowUnixSeconds:checked((ulong)now),
                    rosterValidator:(leaf,_)=>own.Chain.IsAuthorizedMlsLeaf(leaf.SignatureKey,leaf.Credential.Identity)||
                        peer.Chain.IsAuthorizedMlsLeaf(leaf.SignatureKey,leaf.Credential.Identity));
                if(!verified.Matches(joined) || joined.Tree.GetLeaf(checked((int)joined.OwnLeafIndex)) is not { } local ||
                    !local.Credential.Identity.AsSpan().SequenceEqual(account.OwnDeviceId))
                    throw new CryptographicException("Welcome does not match the requested epoch and device.");
                EnsureContactProofs(own,peer);
                token.ThrowIfCancellationRequested();
                vault.CommitDirectSetup(own.Chain,peer.Chain,pending.Request,response,bundle.Reference,joined,false,
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds(),orderedAdmission:true);
                return true;
            }
            finally{ClearAccountSecrets(account);}
        },ct);
    }
}
