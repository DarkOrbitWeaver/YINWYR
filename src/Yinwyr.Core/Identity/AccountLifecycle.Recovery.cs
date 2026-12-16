using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    // Recovery restores identity, not message history or the previous administrator.
    // This entry point requires an unused encrypted installation and explicit user
    // confirmation of the consequences. The offline seed never crosses the service boundary.
    public Task RecoverAccountAsync(string recoveryRecord, string deviceLabel, IVaultKeyProtector adminProtector,
        CancellationToken ct=default) => RunAsync(async token =>
    {
        if(vault.HasAccount()||vault.HasPendingDeviceLink())
            throw new InvalidOperationException("Recovery requires an unused installation.");
        if(!adminProtector.ProbeQualification().CanProtectKeys)
            throw new CryptographicException("Protected administrator key custody is unavailable.");
        if(!RecoveryKeyCodec.TryDecode(recoveryRecord,serviceOrigin,out var decoded) || decoded is null)
            throw new InvalidDataException("Recovery record does not match this service.");
        using(decoded)
        {
            var log=await wire.LookupControlLogAsync(decoded.AccountId,null,token).ConfigureAwait(false);
            var predecessor=ControlChainState.ReplayLog(log);
            byte[] recoveryPublic=SignaturePrimitives.DerivePublicKey(SignatureAlgorithmKind.MlDsa44,decoded.RecoverySeed);
            if(!predecessor.AccountId.AsSpan().SequenceEqual(decoded.AccountId) ||
                !predecessor.RecoveryPublicKey.AsSpan().SequenceEqual(recoveryPublic) || predecessor.IsRetired)
                throw new CryptographicException("Recovery record does not match a live account.");
            string label=HandleRules.SanitizeDisplayText(deviceLabel,64);
            if(label.Length==0) throw new ArgumentException("A device label is required.");
            byte[] deviceId=RandomNumberGenerator.GetBytes(16), capability=RandomNumberGenerator.GetBytes(32);
            byte[] admin=[],mls=[],archive=[],servicePrivate=[];
            try
            {
                byte[] adminPublic,mlsPublic,archivePublic;
                (admin,adminPublic)=SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
                (mls,mlsPublic)=SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
                (archive,archivePublic)=SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
                using var service=ECDsa.Create(ECCurve.NamedCurves.nistP256);
                servicePrivate=service.ExportPkcs8PrivateKey();
                byte[] servicePublic=service.ExportSubjectPublicKeyInfo();
                byte[] adminContext=[.. "yinwyr-admin-v1"u8,..decoded.AccountId,..deviceId];
                byte[] wrappedAdmin=await adminProtector.WrapAsync(admin,adminContext,token).ConfigureAwait(false);
                CryptographicOperations.ZeroMemory(admin);
                var proof=await WitnessRecoveryPredecessorAsync(predecessor,0,token).ConfigureAwait(false);
                long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var replacement=new DeviceIdentityRecord(deviceId,label,servicePublic,mlsPublic,archivePublic,now);
                ulong floor=checked(Math.Max(predecessor.DeletionFloor,predecessor.SyncGeneration)+1);
                byte[] reset=ControlRecordCodec.SignRecoveryReset(decoded.RecoverySeed,recoveryPublic,decoded.AccountId,
                    checked(predecessor.RecoveryGeneration+1),predecessor.HeadDigest,adminPublic,predecessor.Handle,replacement,floor,now);
                CryptographicOperations.ZeroMemory(decoded.RecoverySeed);
                var candidate=ControlChainState.ReplayLog(log);
                candidate.ApplySuccessor(reset);
                byte[] capHash=SHA256.HashData(capability);
                var challenge=await wire.BeginRecoveryAsync(decoded.AccountId,reset,capHash,token).ConfigureAwait(false);
                var credential=await passkeys.CreateAsync(rpId,decoded.AccountId,predecessor.Handle,challenge.Nonce,token).ConfigureAwait(false);
                var account=new StoredAccountState(decoded.AccountId,predecessor.Handle,predecessor.Handle,deviceId,true,
                    servicePrivate,servicePublic,mls,mlsPublic,archive,archivePublic,wrappedAdmin,candidate.HeadDigest,
                    candidate.RecoveryGeneration,0,candidate.DeletionFloor,proof.WitnessTimestamp,false,false);
                var enrollment=new StoredEnrollment(serviceOrigin,credential.CredentialId,capability,false,true);
                // Save the exact candidate and authenticator creation proof before
                // any request that may commit the reset.
                vault.SavePendingRecovery(account,log,reset,proof,enrollment,new StoredEnrollmentCreation(challenge.Id,credential));
                token.ThrowIfCancellationRequested();
                var assertion=await passkeys.AssertAsync(rpId,credential.CredentialId,
                    EnrollmentBinding.AssertionChallenge(challenge,EnrollmentBinding.Compute(reset,capHash,true),credential.CredentialId,true),token).ConfigureAwait(false);
                await WitnessRecoveryPredecessorAsync(predecessor,proof.WitnessTimestamp,token).ConfigureAwait(false);
                var session=await wire.CompleteRecoveryAsync(challenge,reset,capHash,credential,assertion,service,ct:token).ConfigureAwait(false);
                var current=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
                if(!current.OwnDeviceActive) throw new CryptographicException("Recovery device authority unavailable.");
                var updated=vault.LoadAccountState()??throw new InvalidDataException("Recovered account missing.");
                try { Activate(updated,enrollment,session,true,token); }
                finally { ClearAccountSecrets(updated); }
            }
            finally
            {
                foreach(byte[] secret in new[]{admin,mls,archive,servicePrivate,capability})
                    CryptographicOperations.ZeroMemory(secret);
            }
        }
        return true;
    },ct);

    private async Task<AccountSession> RetryRecoveryAsync(StoredAccountState account,StoredEnrollment enrollment,
        PendingEnrollmentRetry pending,ECDsa device,CancellationToken ct)
    {
        var log=vault.LoadControlLog();
        if(log.Count<2 || !log[^1].AsSpan().SequenceEqual(pending.Genesis))
            throw new InvalidDataException("Pending recovery no longer extends the local predecessor.");
        var before=ControlChainState.ReplayLog(log.Take(log.Count-1).ToArray());
        var candidate=ControlChainState.ReplayLog(log);
        if(!candidate.HeadDigest.AsSpan().SequenceEqual(account.ControlChainHeadDigest))
            throw new CryptographicException("Pending recovery changed.");
        await WitnessRecoveryPredecessorAsync(before,account.HighWaterWitnessTimestamp,ct).ConfigureAwait(false);
        byte[] hash=SHA256.HashData(enrollment.InboxWriteCapability);
        var fresh=await wire.BeginRecoveryAsync(account.AccountId,pending.Genesis,hash,ct).ConfigureAwait(false);
        var proof=await passkeys.AssertAsync(rpId,enrollment.CredentialId,
            EnrollmentBinding.AssertionChallenge(fresh,EnrollmentBinding.Compute(pending.Genesis,hash,true),enrollment.CredentialId,true),ct).ConfigureAwait(false);
        await WitnessRecoveryPredecessorAsync(before,account.HighWaterWitnessTimestamp,ct).ConfigureAwait(false);
        return await wire.CompleteRecoveryAsync(fresh,pending.Genesis,hash,pending.Creation.Credential,proof,device,
            pending.Creation.ChallengeId,ct).ConfigureAwait(false);
    }

    private async Task<FreshnessDecision> WitnessRecoveryPredecessorAsync(ControlChainState predecessor,long highWaterTimestamp,CancellationToken ct)
    {
        var verifier=witness??throw new CryptographicException("Independent directory witness unavailable.");
        byte[] nonce=RandomNumberGenerator.GetBytes(16);
        var commitment=await verifier.FetchFreshCommitmentAsync(predecessor.AccountId,predecessor.HeadDigest,nonce,ct).ConfigureAwait(false);
        var proof=FreshnessEvaluator.Evaluate(predecessor,commitment,nonce,verifier.WitnessPublicKey,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(),highWaterTimestamp,predecessor.DeletionFloor);
        if(!proof.IsCurrentFor(predecessor,DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
            throw new CryptographicException("Recovery predecessor is not current; do not issue another reset blindly.");
        return proof;
    }
}
