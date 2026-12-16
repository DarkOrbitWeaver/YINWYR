using System.Security.Cryptography;
using Yinwyr.Core.Mls;
using Yinwyr.Core.Crypto;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    // Direct setup is currently restricted to one active device per account.
    // Membership changes need a witnessed MLS repair before sending is allowed.
    public Task<byte[]> CreateDirectConversationRequestAsync(byte[] peerAccountId,CancellationToken ct=default)
    {
        byte[] peerId=peerAccountId.ToArray();
        return RunAsync(async token=>
        {
            RequireServiceSession();
            var own=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            var peer=await RefreshPeerDirectoryAsync(peerId,token).ConfigureAwait(false);
            EnsureContactProofs(own,peer);
            RequireDirectSetupRoster(own.Chain,peer.Chain);
            if(PairingCeremony.ShouldCreateCanonicalGroup(own.Chain.AccountId,peerId))
                throw new InvalidOperationException("This device is the canonical creator; accept the other contact's request.");
            long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using var prior=vault.LoadDirectSetup(peerId);
            if(prior is not null)
            {
                if(prior.Completed) throw new InvalidOperationException("Conversation already established.");
                DirectConversationHandshake.VerifyRequest(prior.Request,serviceOrigin,own.Chain,peer.Chain,now);
                return prior.Request;
            }
            var account=vault.LoadAccountState()??throw new InvalidOperationException("Account unavailable.");
            try
            {
                long expiry=checked(now+DirectConversationHandshake.RequestLifetimeSeconds);
                using var package=MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020,
                    MlsCredential.Basic(account.OwnDeviceId),account.MlsSigningPrivateSeed,account.MlsSigningPublicKey,
                    checked((ulong)now),checked((ulong)expiry));
                byte[] request=DirectConversationHandshake.CreateRequest(serviceOrigin,own.Chain,peer.Chain,
                    account.OwnDeviceId,account.MlsSigningPrivateSeed,package,expiry);
                vault.StageDirectRequest(peerId,request,package);
                return request;
            }
            finally{ClearAccountSecrets(account);}
        },ct);
    }

    public Task<byte[]> AcceptDirectConversationRequestAsync(byte[] peerAccountId,byte[] exactRequest,CancellationToken ct=default)
    {
        byte[] peerId=peerAccountId.ToArray(),request=exactRequest.ToArray();
        return RunAsync(async token=>
        {
            RequireServiceSession();
            var own=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            var peer=await RefreshPeerDirectoryAsync(peerId,token).ConfigureAwait(false);
            EnsureContactProofs(own,peer);
            RequireDirectSetupRoster(own.Chain,peer.Chain);
            if(!PairingCeremony.ShouldCreateCanonicalGroup(own.Chain.AccountId,peerId))
                throw new InvalidOperationException("Only the canonical creator may accept a direct request.");
            long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using var prior=vault.LoadDirectSetup(peerId);
            if(prior is not null)
            {
                if(!prior.Completed || prior.Response is null || !prior.Request.AsSpan().SequenceEqual(request))
                    throw new InvalidOperationException("A different conversation setup already exists.");
                DirectConversationHandshake.VerifyResponse(prior.Response,serviceOrigin,own.Chain,peer.Chain,request);
                return prior.Response;
            }
            var verified=DirectConversationHandshake.VerifyRequest(request,serviceOrigin,peer.Chain,own.Chain,now);
            var package=MlsKeyPackage.DecodeMlsMessage(verified.Package);
            var account=vault.LoadAccountState()??throw new InvalidOperationException("Account unavailable.");
            try
            {
                byte[] groupId=PairingCeremony.DeriveCanonicalDirectGroupId(account.AccountId,peerId,own.Chain.RecoveryGeneration,peer.Chain.RecoveryGeneration);
                using var session=MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020,groupId,
                    MlsCredential.Basic(account.OwnDeviceId),account.MlsSigningPrivateSeed,account.MlsSigningPublicKey);
                using var commit=session.CreateCommit([new Proposal(ProposalType.Add,AddKeyPackage:package)],forcePath:true,nowUnixSeconds:checked((ulong)now),
                    rosterValidator:(leaf,_)=>own.Chain.IsAuthorizedMlsLeaf(leaf.SignatureKey,leaf.Credential.Identity)||peer.Chain.IsAuthorizedMlsLeaf(leaf.SignatureKey,leaf.Credential.Identity));
                byte[] response=DirectConversationHandshake.CreateResponse(serviceOrigin,own.Chain,peer.Chain,
                    account.OwnDeviceId,account.MlsSigningPrivateSeed,request,
                    commit.WelcomeBytes??throw new CryptographicException("MLS Welcome missing."));
                EnsureContactProofs(own,peer);
                token.ThrowIfCancellationRequested();
                vault.CommitDirectSetup(own.Chain,peer.Chain,request,response,package.Reference(MlsCipherSuite.PqHybrid0x0020),
                    commit.NextSession,true,DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                return response;
            }
            finally{ClearAccountSecrets(account);}
        },ct);
    }

    public Task<bool> CompleteDirectConversationAsync(byte[] peerAccountId,byte[] exactResponse,CancellationToken ct=default)
    {
        byte[] peerId=peerAccountId.ToArray(),response=exactResponse.ToArray();
        return RunAsync(async token=>
        {
            RequireServiceSession();
            var own=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            var peer=await RefreshPeerDirectoryAsync(peerId,token).ConfigureAwait(false);
            EnsureContactProofs(own,peer);
            RequireDirectSetupRoster(own.Chain,peer.Chain);
            using var pending=vault.LoadDirectSetup(peerId)??throw new InvalidOperationException("No pending direct request.");
            if(pending.Completed)
            {
                if(pending.Response is null || !pending.Response.AsSpan().SequenceEqual(response))
                    throw new CryptographicException("Direct setup response changed.");
                return true;
            }
            long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var request=DirectConversationHandshake.VerifyRequest(pending.Request,serviceOrigin,own.Chain,peer.Chain,now);
            var verified=DirectConversationHandshake.VerifyResponse(response,serviceOrigin,peer.Chain,own.Chain,pending.Request);
            var kp=MlsKeyPackage.DecodeMlsMessage(request.Package);
            var account=vault.LoadAccountState()??throw new InvalidOperationException("Account unavailable.");
            try
            {
                using var bundle=new MlsKeyPackageBundle(kp,kp.Reference(MlsCipherSuite.PqHybrid0x0020),
                    pending.InitPrivate?.ToArray()??throw new InvalidDataException("Missing pending init key."),
                    pending.LeafPrivate?.ToArray()??throw new InvalidDataException("Missing pending leaf key."),
                    account.MlsSigningPrivateSeed.ToArray());
                using var session=MlsGroupSession.JoinFromWelcome(verified.Welcome,bundle,nowUnixSeconds:checked((ulong)now),
                    rosterValidator:(leaf,_)=>own.Chain.IsAuthorizedMlsLeaf(leaf.SignatureKey,leaf.Credential.Identity)||
                        peer.Chain.IsAuthorizedMlsLeaf(leaf.SignatureKey,leaf.Credential.Identity));
                EnsureContactProofs(own,peer);
                token.ThrowIfCancellationRequested();
                vault.CommitDirectSetup(own.Chain,peer.Chain,pending.Request,response,bundle.Reference,session,false,
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                return true;
            }
            finally{ClearAccountSecrets(account);}
        },ct);
    }

    private static void RequireDirectSetupRoster(ControlChainState own,ControlChainState peer)
    {
        if(own.ActiveDevices.Count!=1 || peer.ActiveDevices.Count!=1)
            throw new InvalidOperationException("Multi-device conversation admission requires MLS roster repair.");
    }
}
