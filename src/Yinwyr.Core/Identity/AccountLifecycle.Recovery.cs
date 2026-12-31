using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    private const string UnconfirmedRecovery = "This device can't confirm that account recovery.";

    private void RequireConfirmedRecoveryGeneration(ControlChainState chain, ulong acceptedGeneration = 1)
    {
        // A signed higher generation alone does not prove the recovery wait or absence of rejection.
        if (!allowUnqualifiedRecovery && chain.RecoveryGeneration > acceptedGeneration)
            throw new CryptographicException(UnconfirmedRecovery);
    }

    // Recovery restores identity, not message history or the previous administrator.
    // This entry point requires an unused encrypted installation and explicit user
    // confirmation of the consequences. The offline seed never crosses the service boundary.
    public Task RecoverAccountAsync(string recoveryRecord, string newPassword, string deviceLabel,
        IVaultKeyProtector adminProtector, CancellationToken ct = default) => RunAsync(async token =>
    {
        if (!allowUnqualifiedRecovery)
            throw new InvalidOperationException("Clean-device recovery is unavailable.");
        if (vault.HasAccount() || vault.HasPendingDeviceLink())
            throw new InvalidOperationException("Recovery requires an unused installation.");
        if (!adminProtector.ProbeQualification().CanProtectPrivateKeys)
            throw new CryptographicException("Protected administrator key custody is unavailable.");
        AccountPasswordCheck passwordCheck = AccountPassword.Validate(newPassword);
        if (!passwordCheck.IsValid) throw new ArgumentException(passwordCheck.ErrorMessage, nameof(newPassword));
        if (!RecoveryKeyCodec.TryDecode(recoveryRecord, serviceOrigin, out var decoded) || decoded is null)
            throw new InvalidDataException("Recovery record does not match this service.");
        using (decoded)
        {
            var log = await wire.LookupControlLogAsync(decoded.AccountId, null, token).ConfigureAwait(false);
            var predecessor = ControlChainState.ReplayLog(log);
            byte[] recoveryPublic = SignaturePrimitives.DerivePublicKey(SignatureAlgorithmKind.MlDsa44, decoded.RecoverySeed);
            if (!predecessor.AccountId.AsSpan().SequenceEqual(decoded.AccountId) ||
                !predecessor.RecoveryPublicKey.AsSpan().SequenceEqual(recoveryPublic) || predecessor.IsRetired)
                throw new CryptographicException("Recovery record does not match a live account.");
            string label = HandleRules.SanitizeDisplayText(deviceLabel, 64);
            if (label.Length == 0) throw new ArgumentException("A device label is required.", nameof(deviceLabel));

            byte[] deviceId = RandomNumberGenerator.GetBytes(16), capability = RandomNumberGenerator.GetBytes(32);
            byte[] passwordSalt = RandomNumberGenerator.GetBytes(AccountPassword.SaltLength);
            byte[] admin = [], mls = [], archive = [], servicePrivate = [], passwordKey = [];
            try
            {
                byte[] adminPublic, mlsPublic, archivePublic;
                (admin, adminPublic) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
                (mls, mlsPublic) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
                (archive, archivePublic) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
                using var service = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                servicePrivate = service.ExportPkcs8PrivateKey();
                byte[] servicePublic = service.ExportSubjectPublicKeyInfo();
                byte[] adminContext = [.. "yinwyr-admin-v1"u8, .. decoded.AccountId, .. deviceId];
                byte[] wrappedAdmin = await adminProtector.WrapAsync(admin, adminContext, token).ConfigureAwait(false);
                CryptographicOperations.ZeroMemory(admin);
                var proof = await WitnessRecoveryPredecessorAsync(predecessor, 0, token).ConfigureAwait(false);
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var replacement = new DeviceIdentityRecord(deviceId, label, servicePublic, mlsPublic, archivePublic, now);
                ulong floor = checked(Math.Max(predecessor.DeletionFloor, predecessor.SyncGeneration) + 1);
                byte[] reset = ControlRecordCodec.SignRecoveryReset(decoded.RecoverySeed, recoveryPublic, decoded.AccountId,
                    checked(predecessor.RecoveryGeneration + 1), predecessor.HeadDigest, adminPublic, predecessor.Handle, replacement, floor, now);
                CryptographicOperations.ZeroMemory(decoded.RecoverySeed);
                var candidate = ControlChainState.ReplayLog(log);
                candidate.ApplySuccessor(reset);
                byte[] capHash = SHA256.HashData(capability);
                var account = new StoredAccountState(decoded.AccountId, predecessor.Handle, predecessor.Handle, deviceId, true,
                    servicePrivate, servicePublic, mls, mlsPublic, archive, archivePublic, wrappedAdmin, candidate.HeadDigest,
                    candidate.RecoveryGeneration, 0, candidate.DeletionFloor, proof.WitnessTimestamp, false, false);
                var enrollment = new StoredEnrollment(serviceOrigin, passwordSalt, AccountPassword.KdfIterations,
                    capability, false, true);
                // Save the exact candidate and password KDF parameters before any request can commit the reset.
                vault.SavePendingRecovery(account, log, reset, proof, enrollment);
                token.ThrowIfCancellationRequested();
                passwordKey = await Task.Run(() => AccountPassword.DeriveKey(newPassword, passwordSalt), token).ConfigureAwait(false);
                var challenge = await wire.BeginRecoveryAsync(decoded.AccountId, reset, capHash,
                    passwordKey, passwordSalt, AccountPassword.KdfIterations, token).ConfigureAwait(false);
                await WitnessRecoveryPredecessorAsync(predecessor, proof.WitnessTimestamp, token).ConfigureAwait(false);
                var session = await wire.CompleteRecoveryAsync(challenge, reset, capHash, passwordKey, passwordSalt,
                    AccountPassword.KdfIterations, service, token).ConfigureAwait(false);
                var updated = await ReadConfirmedRecoveryAsync(token).ConfigureAwait(false);
                try { Activate(updated, enrollment, session, true, token); }
                finally { ClearAccountSecrets(updated); }
                // Recovery cannot bring back privacy choices kept on other
                // devices. Start restrictive without repeating the chooser;
                // each control stays changeable locally in Settings.
                vault.SetEnrollmentPrivacy(true);
            }
            finally
            {
                foreach (byte[] secret in new[] { admin, mls, archive, servicePrivate, capability, passwordKey })
                    CryptographicOperations.ZeroMemory(secret);
            }
        }
        return true;
    }, ct);

    private async Task<StoredAccountState> ReadConfirmedRecoveryAsync(CancellationToken ct)
    {
        var current = await RefreshDirectoryCoreAsync(ct).ConfigureAwait(false);
        if (!current.OwnDeviceActive) throw new CryptographicException("Recovery device could not be confirmed.");
        return vault.LoadAccountState() ?? throw new InvalidDataException("Recovered account missing.");
    }

    private async Task<FreshnessDecision> WitnessRecoveryPredecessorAsync(ControlChainState predecessor, long highWaterTimestamp, CancellationToken ct)
    {
        var verifier = witness ?? throw new CryptographicException("Independent directory witness unavailable.");
        byte[] nonce = RandomNumberGenerator.GetBytes(16);
        var commitment = await verifier.FetchFreshCommitmentAsync(predecessor.AccountId, predecessor.HeadDigest, nonce, ct).ConfigureAwait(false);
        var proof = FreshnessEvaluator.Evaluate(predecessor, commitment, nonce, verifier.WitnessPublicKey,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(), highWaterTimestamp, predecessor.DeletionFloor);
        if (!proof.IsCurrentFor(predecessor, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
            throw new CryptographicException("Recovery predecessor is not current; do not issue another reset blindly.");
        return proof;
    }
}
