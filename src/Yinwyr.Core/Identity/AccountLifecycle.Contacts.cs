using System.Security.Cryptography;
using Yinwyr.Core.Storage;

namespace Yinwyr.Core.Identity;

public sealed record WitnessedContact(ControlChainState Chain,FreshnessDecision Freshness);

public sealed partial class AccountLifecycle
{
    // The fingerprint must come from an independently authenticated comparison,
    // never from the directory response itself.
    public Task<WitnessedContact> VerifyContactAsync(byte[] accountId,byte[] independentlyVerifiedFingerprint,
        CancellationToken ct=default)
    {
        byte[] id=accountId.ToArray(),fingerprint=independentlyVerifiedFingerprint.ToArray();
        return RunAsync(async token=>
        {
            var own=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            if(!own.OwnDeviceActive)throw new CryptographicException("Own device authority unavailable.");
            return await FetchPeerDirectoryAsync(id,fingerprint,true,token).ConfigureAwait(false);
        },ct);
    }

    // The root the directory publishes for a contact right now, without saving anything. It exists
    // so a person can compare the code their contact advertises after the saved one stopped matching.
    // It is not trusted until VerifyContactAsync confirms it against the witness.
    public Task<byte[]> ReadCurrentContactRootAsync(byte[] accountId,CancellationToken ct=default)
    {
        byte[] id=accountId.ToArray();
        return RunAsync(async token=>
        {
            var log=await wire.LookupControlLogAsync(id,null,token).ConfigureAwait(false);
            var chain=ControlChainState.ReplayLog(log);
            if(!chain.AccountId.AsSpan().SequenceEqual(id))
                throw new CryptographicException("The directory returned a different account.");
            return RecoveryKeyCodec.ComputeRootFingerprint(chain.RootIdentityMaterial);
        },ct);
    }

    private async Task<WitnessedContact> RefreshPeerDirectoryAsync(byte[] peerId,CancellationToken ct,FreshnessBatch? batch=null)
    {
        var contact=vault.FindContact(peerId)??throw new InvalidOperationException("Unknown contact.");
        if(contact.Trust is not (FriendTrustState.Verified or FriendTrustState.Pinned))
            throw new CryptographicException("Contact is not independently verified.");
        try
        {
            return await FetchPeerDirectoryAsync(peerId,RecoveryKeyCodec.ComputeRootFingerprint(contact.RecoveryPublicKey),false,ct,
                batch:batch).ConfigureAwait(false);
        }
        catch(ContactIdentityMismatchException)
        {
            // Recorded here so the chat itself says what happened and offers the comparison, instead
            // of failing every send with an error the person cannot act on.
            vault.MarkContactIdentityChanged(peerId);
            throw new ContactIdentityMismatchException(
                "Their safety code no longer matches the one saved here. Compare the codes to connect this chat again.");
        }
    }

    // The stored prefix is usable only when it replays to the saved head and still carries the
    // root fingerprint the person verified. The batch pre-fetch and the fast path share this.
    private ControlChainState? ReplayStoredPeerLog(byte[] peerId,byte[] fingerprint,PeerCheckpoint checkpoint)
    {
        try
        {
            var storedLog=vault.LoadPeerControlLog(peerId);
            if(storedLog.Count==0)return null;
            var storedChain=ControlChainState.ReplayLog(storedLog);
            if(!storedChain.AccountId.AsSpan().SequenceEqual(peerId) ||
                !storedChain.HeadDigest.AsSpan().SequenceEqual(checkpoint.HeadDigest) ||
                !CryptographicOperations.FixedTimeEquals(RecoveryKeyCodec.ComputeRootFingerprint(storedChain.RootIdentityMaterial),fingerprint))
                return null;
            return storedChain;
        }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException)
        {
            // Stored prefix unusable; the caller takes the full lookup.
            return null;
        }
    }

    // A head this pass already fetched is used once. Otherwise the witness is asked for this
    // account alone, which is what a pass that could not batch falls back to.
    private async Task<FreshnessDecision?> ProofForStoredPeerAsync(HttpFreshnessWitness verifier,byte[] peerId,
        ControlChainState storedChain,PeerCheckpoint checkpoint,FreshnessBatch? batch,CancellationToken ct)
    {
        if(batch?.Take(peerId) is { } batched)
            return batched.Chain.HeadDigest.AsSpan().SequenceEqual(storedChain.HeadDigest)?batched.Decision:null;
        try
        {
            byte[] nonce=RandomNumberGenerator.GetBytes(16);
            var commitment=await verifier.FetchFreshCommitmentAsync(peerId,storedChain.HeadDigest,nonce,ct).ConfigureAwait(false);
            return FreshnessEvaluator.Evaluate(storedChain,commitment,nonce,verifier.WitnessPublicKey,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(),checkpoint.WitnessTimestamp,checkpoint.DeletionFloor);
        }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException)
        {
            return null;
        }
    }

    private async Task<WitnessedContact> FetchPeerDirectoryAsync(byte[] peerId,byte[] fingerprint,bool allowNewPin,CancellationToken ct,
        bool allowBlockedRefresh=false,bool newPersonPin=false,FreshnessBatch? batch=null)
    {
        if(peerId.Length!=32||fingerprint.Length!=32)throw new ArgumentException("Full account ID and fingerprint required.");
        var verifier=witness??throw new InvalidOperationException("Independent directory witness unavailable.");
        var checkpoint=vault.ReadPeerCheckpoint(peerId);
        // Witness-first: if the witness still commits to the stored head, the
        // stored log replay is already fully verified and no directory lookup
        // is spent. Any mismatch falls through to the full lookup below.
        // A new pin always takes the full lookup, because only that path saves it.
        if (checkpoint is not null && !allowNewPin && !newPersonPin)
        {
            var storedChain=ReplayStoredPeerLog(peerId,fingerprint,checkpoint);
            if (storedChain is not null)
            {
                var fastProof=await ProofForStoredPeerAsync(verifier,peerId,storedChain,checkpoint,batch,ct).ConfigureAwait(false);
                if (fastProof is not null && fastProof.ConfirmsControlHead(storedChain,DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
                    return new WitnessedContact(storedChain,fastProof);
            }
        }
        var log=await wire.LookupControlLogAsync(peerId,null,ct).ConfigureAwait(false);
        var chain=ControlChainState.ReplayLog(log);
        if(!chain.AccountId.AsSpan().SequenceEqual(peerId) ||
            !CryptographicOperations.FixedTimeEquals(RecoveryKeyCodec.ComputeRootFingerprint(chain.RootIdentityMaterial),fingerprint))
            throw new ContactIdentityMismatchException("Contact identity does not match the verified fingerprint.");
        ulong acceptedGeneration = 1;
        if (checkpoint is { RecoveryGeneration: > 1 } &&
            vault.FindContact(peerId) is { } savedContact &&
            savedContact.RecoveryPublicKey.AsSpan().SequenceEqual(chain.RootIdentityMaterial))
            acceptedGeneration = checkpoint.RecoveryGeneration;
        RequireConfirmedRecoveryGeneration(chain, acceptedGeneration);
        byte[] nonce=RandomNumberGenerator.GetBytes(16);
        var commitment=await verifier.FetchFreshCommitmentAsync(peerId,chain.HeadDigest,nonce,ct).ConfigureAwait(false);
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var proof=FreshnessEvaluator.Evaluate(chain,commitment,nonce,verifier.WitnessPublicKey,now,
            checkpoint?.WitnessTimestamp??0,checkpoint?.DeletionFloor??0);
        if(!proof.ConfirmsControlHead(chain,now))throw new CryptographicException(proof.Reason);
        ct.ThrowIfCancellationRequested();
        bool active=vault.SaveWitnessedPeerDirectory(fingerprint,log,proof,now,allowNewPin,allowBlockedRefresh,newPersonPin);
        if(chain.IsRetired)throw new CryptographicException("This contact's account has been closed.");
        if(!active)
            throw new CryptographicException("Contact recovered their identity. Compare the full fingerprint again before reconnecting.");
        return new WitnessedContact(chain,proof);
    }

    // The returned signed record contains a write secret. Transfer it only over
    // an independently authenticated private channel or an authorized MLS group.
    public Task<byte[]> IssueMailboxGrantAsync(byte[] peerAccountId,bool rotate=false,bool reauthorize=false,CancellationToken ct=default)
    {
        byte[] peerId=peerAccountId.ToArray();
        return RunAsync(token=>IssueMailboxGrantBodyAsync(peerId,rotate,reauthorize,token),ct);
    }

    // Runs inside the caller gate so UnblockContactAsync can reuse it without nesting RunAsync.
    private async Task<byte[]> IssueMailboxGrantBodyAsync(byte[] peerId,bool rotate,bool reauthorize,CancellationToken token)
    {
        RequireServiceSession();
        var own=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
        WitnessedContact peer;
        if(reauthorize)
        {
            var contact=vault.FindContact(peerId)??throw new InvalidOperationException("Unknown contact.");
            if(contact.Trust is not (FriendTrustState.Verified or FriendTrustState.Pinned or FriendTrustState.Blocked))
                throw new CryptographicException("Contact is not independently verified.");
            peer=await FetchPeerDirectoryAsync(peerId,RecoveryKeyCodec.ComputeRootFingerprint(contact.RecoveryPublicKey),
                false,token,allowBlockedRefresh:true).ConfigureAwait(false);
        }
        else
        {
            peer=await RefreshPeerDirectoryAsync(peerId,token).ConfigureAwait(false);
        }
        EnsureContactProofs(own,peer);
        using var prior=vault.LoadIssuedCapability(peerId);
        if(prior is {Active:false} && !reauthorize)
            throw new InvalidOperationException("Revoked relationship requires explicit reauthorization.");
        bool changed=prior is not null && prior.PeerRecoveryGeneration!=peer.Chain.RecoveryGeneration;
        // A staged generation must be confirmed before the row can move to the next one.
        if(prior is not null && !prior.Confirmed)
            await ConfirmCapabilityAsync(peerId,prior,token).ConfigureAwait(false);
        bool create=prior is null || changed || !prior.Active || rotate;
        using var next=create?new IssuedMailboxCapability(prior?.Id??RandomNumberGenerator.GetBytes(16),
            prior is null?1:checked(prior.Generation+1),RandomNumberGenerator.GetBytes(32),true,false,peer.Chain.RecoveryGeneration):null;
        var chosen=next??prior??throw new InvalidOperationException("Capability unavailable.");
        if(next is not null)
        {
            vault.StageIssuedCapability(peerId,prior is null?null:prior with {Confirmed=true},next);
            await ConfirmCapabilityAsync(peerId,next,token).ConfigureAwait(false);
        }
        EnsureContactProofs(own,peer);
        var account=vault.LoadAccountState()??throw new InvalidOperationException("Account not initialized.");
        try
        {
            if(!own.Chain.IsAuthorizedMlsLeaf(account.MlsSigningPublicKey,account.OwnDeviceId))
                throw new CryptographicException("Device signing authority unavailable.");
            return MailboxCapabilityGrant.Sign(account.MlsSigningPrivateSeed,new MailboxCapabilityGrant(
                account.AccountId,account.OwnDeviceId,peerId,chosen.Id,chosen.Generation,own.Chain.RecoveryGeneration,chosen.Secret,peer.Chain.RecoveryGeneration));
        }
        finally{ClearAccountSecrets(account);}
    }

    public Task<bool> AcceptMailboxGrantAsync(byte[] peerAccountId,byte[] signedGrant,CancellationToken ct=default)
    {
        byte[] peerId=peerAccountId.ToArray(),grant=signedGrant.ToArray();
        return RunAsync(async token=>
        {
            try
            {
                var own=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
                var peer=await RefreshPeerDirectoryAsync(peerId,token).ConfigureAwait(false);
                EnsureContactProofs(own,peer);
                vault.ApplyVerifiedMailboxGrant(grant,own.Chain,peer.Chain,own.Freshness,peer.Freshness,DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                return true;
            }
            finally{CryptographicOperations.ZeroMemory(grant);}
        },ct);
    }

    // Blocking works without a connection. Until the service has revoked the mailbox grant this person
    // holds, they can still fill our inbox, so the next sync finishes that part.
    public Task<bool> BlockContactAsync(byte[] peerAccountId, CancellationToken ct = default)
    {
        byte[] peerId = peerAccountId.ToArray();
        return RunAsync(async token =>
        {
            if (!vault.SetContactTrust(peerId, FriendTrustState.Blocked, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
                throw new InvalidOperationException("Unknown contact.");
            try { await RevokeMailboxGrantAsync(peerId, token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpRequestException or IOException or SessionExpiredException or CryptographicException)
            {
                System.Diagnostics.Trace.TraceWarning($"Blocked here; the service is told at the next sync ({ex.GetType().Name}).");
            }
            return true;
        }, ct);
    }

    private async Task RevokeMailboxGrantAsync(byte[] peerId, CancellationToken token)
    {
        using var prior = vault.LoadIssuedCapability(peerId);
        if (prior is null or { Active: false, Confirmed: true }) return;
        RequireServiceSession();
        var own = await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
        if (!own.OwnDeviceActive || !own.Freshness.IsCurrentFor(own.Chain, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
            throw new CryptographicException("Own device authority unavailable; blocked locally.");
        if (!prior.Confirmed) await ConfirmCapabilityAsync(peerId, prior, token).ConfigureAwait(false);
        if (!prior.Active) return;
        using var revoked = new IssuedMailboxCapability(prior.Id, checked(prior.Generation + 1), prior.Secret.ToArray(), false, false, prior.PeerRecoveryGeneration);
        vault.StageIssuedCapability(peerId, prior with { Confirmed = true }, revoked);
        await ConfirmCapabilityAsync(peerId, revoked, token).ConfigureAwait(false);
    }

    // Lifting a block re-proves the pinned identity and issues the next active mailbox
    // capability generation while the contact is still blocked, so a failed check or
    // update leaves the block in place for a retry. The next sync sends them the new grant.
    public Task<bool> UnblockContactAsync(byte[] peerAccountId, CancellationToken ct = default)
    {
        byte[] peerId = peerAccountId.ToArray();
        return RunAsync(async token =>
        {
            RequireServiceSession();
            var contact = vault.FindContact(peerId) ?? throw new InvalidOperationException("Unknown contact.");
            if (contact.Trust != FriendTrustState.Blocked) throw new InvalidOperationException("Contact is not blocked.");
            byte[] grant = await IssueMailboxGrantBodyAsync(peerId, rotate: false, reauthorize: true, token).ConfigureAwait(false);
            try
            {
                // A recovery reset during the directory refresh flips trust to IdentityChanged; never overwrite that.
                if (vault.FindContact(peerId)?.Trust != FriendTrustState.Blocked)
                    throw new CryptographicException("Contact requires explicit identity resolution.");
                QueueGrant(peerId);
                if (!vault.SetContactTrust(peerId, FriendTrustState.Pinned, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
                    throw new InvalidOperationException("Unknown contact.");
                return true;
            }
            finally { CryptographicOperations.ZeroMemory(grant); }
        }, ct);
    }

    private async Task ConfirmCapabilityAsync(byte[] peerId,IssuedMailboxCapability capability,CancellationToken ct)
    {
        await wire.UpdateMailboxCapabilityAsync(capability.Id,capability.Generation,SHA256.HashData(capability.Secret),capability.Active,ct)
            .ConfigureAwait(false);
        vault.ConfirmIssuedCapability(peerId,capability);
    }

    private void RequireServiceSession()
    {
        if(SessionExpiresAtUnixSeconds<=DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new SessionExpiredException();
    }

    private static void EnsureContactProofs(WitnessedDirectory own,WitnessedContact peer)
    {
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if(!own.OwnDeviceActive || !own.Freshness.IsCurrentFor(own.Chain,now) || !peer.Freshness.IsCurrentFor(peer.Chain,now))
            throw new CryptographicException("Current account and contact proofs required.");
    }
}
