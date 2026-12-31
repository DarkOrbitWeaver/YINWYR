using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;

namespace Yinwyr.Core.Identity;

public sealed record WitnessedDirectory(ControlChainState Chain, FreshnessDecision Freshness, bool OwnDeviceActive);

public sealed record WitnessedDeviceApproval(byte[] AdmissionDigest, byte[] ApprovalReturn, WitnessedDirectory Directory);

// A revoke-all that stopped partway. Removals already confirmed stay removed;
// the counts here are what a fresh directory check reported.
public sealed class PartialDeviceRevocationException : InvalidOperationException
{
    public PartialDeviceRevocationException(int removedCount, int totalCount, int remainingCount,
        bool rosterChanged, Exception? innerException = null)
        : base(remainingCount < 0
            ? "Couldn't confirm removal. Check your devices, then try again."
            : rosterChanged
                ? $"Removed {removedCount} of {totalCount} other devices. The device list changed, so removal stopped. Review your devices before trying again."
                : $"Removed {removedCount} of {totalCount} other devices. {remainingCount} still linked.", innerException)
    {
        RemovedCount = removedCount;
        TotalCount = totalCount;
        RemainingCount = remainingCount;
        RosterChanged = rosterChanged;
    }

    public int RemovedCount { get; }
    public int TotalCount { get; }
    // -1 means the outcome could not be confirmed, so no count is claimed.
    public int RemainingCount { get; }
    public bool RosterChanged { get; }
}

public sealed partial class AccountLifecycle
{
    public Task<byte[]> LookupAccountIdAsync(string rawHandle, CancellationToken ct = default) => RunAsync(async token =>
    {
        string handle = HandleRules.NormalizeAndValidate(rawHandle);
        var log = await wire.LookupControlLogAsync(null, handle, token).ConfigureAwait(false);
        var chain = UsernameSearch.Match(log, handle) ?? throw new InvalidDataException("Account not found.");
        if (chain.IsRetired) throw new InvalidDataException("This account has been closed.");
        return chain.AccountId.ToArray();
    }, ct);

    // Service authentication and current membership are separate authorities.
    // The witness is owner-configured and pinned; a service response never supplies it.
    // Confirms with Alpha's signed control chain and the pinned witness before a
    // device ever erases its local vault. Never trusts a raw relay 401.
    public async Task<(bool Removed, bool EraseLocal)> ReadOwnRemovalProofAsync(CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await RunAsync(async token =>
            {
                if (HasWitnessedClosureLocally()) return (true, false);
                var current = await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
                if (current.OwnDeviceActive) return (false, false);
                var checkpoint = vault.ReadDirectoryCheckpoint();
                return (true, current.Chain.ShouldEraseLocal(checkpoint.DeviceId));
            }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or
            HttpRequestException or IOException or CryptographicException or InvalidDataException or
            InvalidOperationException)
        {
            return (false, false);
        }
    }

    public async Task<bool> VerifyOwnDeviceRemovedAsync(CancellationToken ct = default) =>
        (await ReadOwnRemovalProofAsync(ct).ConfigureAwait(false)).Removed;

    private void NotifyIfTampered(FreshnessDecision decision)
    {
        if (decision.Status is FreshnessStatus.ConflictingHead or FreshnessStatus.FloorRegression or FreshnessStatus.ClockRegression)
            FreshnessAlert?.Invoke(decision.Status, decision.Reason);
    }

    private async Task<WitnessedDirectory> RefreshDirectoryCoreAsync(CancellationToken ct)
    {
        var verifier = witness ?? throw new InvalidOperationException("Independent directory witness unavailable.");
        var checkpoint = vault.ReadDirectoryCheckpoint();
        if (checkpoint.Unavailable) throw new InvalidOperationException("Account authority unavailable.");
        // Witness-first for our own log too: a commitment to the stored head
        // confirms the replayed stored chain without spending a lookup.
        var storedOwnLog = vault.LoadControlLog();
        if (storedOwnLog.Count > 0 && checkpoint.HeadDigest.Length == 48)
        {
            try
            {
                var storedChain = ControlChainState.ReplayLog(storedOwnLog);
                if (storedChain.AccountId.AsSpan().SequenceEqual(checkpoint.AccountId) &&
                    storedChain.HeadDigest.AsSpan().SequenceEqual(checkpoint.HeadDigest))
                {
                    long fastNow = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    byte[] fastNonce = RandomNumberGenerator.GetBytes(16);
                    var fastCommitment = await verifier.FetchFreshCommitmentAsync(storedChain.AccountId, storedChain.HeadDigest, fastNonce, ct).ConfigureAwait(false);
                    if (fastCommitment is not null && fastCommitment.ControlHeadDigest.AsSpan().SequenceEqual(storedChain.HeadDigest))
                    {
                        var fastDecision = FreshnessEvaluator.Evaluate(storedChain, fastCommitment, fastNonce, verifier.WitnessPublicKey,
                            fastNow, checkpoint.WitnessTimestamp, checkpoint.DeletionFloor);
                        if (fastDecision.ConfirmsControlHead(storedChain, fastNow))
                        {
                            bool fastActive = !storedChain.IsRetired &&
                                storedChain.ActiveDevices.Any(d => d.DeviceId.AsSpan().SequenceEqual(checkpoint.DeviceId));
                            if (!fastActive) ClearSession();
                            return new WitnessedDirectory(storedChain, fastDecision, fastActive);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or CryptographicException)
            {
                // Stored log unusable; fall through to the full lookup.
            }
        }
        var log = await wire.LookupControlLogAsync(checkpoint.AccountId, null, ct).ConfigureAwait(false);
        if (log.Count == 0) throw new InvalidDataException("Directory account unavailable.");
        var chain = ControlChainState.ReplayLog(log);
        if (!chain.AccountId.AsSpan().SequenceEqual(checkpoint.AccountId))
            throw new CryptographicException("Directory returned a different identity.");
        RequireConfirmedRecoveryGeneration(chain, checkpoint.Generation);

        byte[] nonce = RandomNumberGenerator.GetBytes(16);
        var commitment = await verifier.FetchFreshCommitmentAsync(chain.AccountId, chain.HeadDigest, nonce, ct)
            .ConfigureAwait(false);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var decision = FreshnessEvaluator.Evaluate(chain, commitment, nonce, verifier.WitnessPublicKey,
            now, checkpoint.WitnessTimestamp, checkpoint.DeletionFloor);
        if (!decision.ConfirmsControlHead(chain, now))
        {
            NotifyIfTampered(decision);
            throw new CryptographicException(decision.Reason);
        }
        ct.ThrowIfCancellationRequested();
        vault.ApplyWitnessedControlLog(log, decision, now);
        bool active = !chain.IsRetired && chain.ActiveDevices.Any(d => d.DeviceId.AsSpan().SequenceEqual(checkpoint.DeviceId));
        if (!active) ClearSession();
        return new WitnessedDirectory(chain, decision, active);
    }

    public Task<WitnessedDirectory> RenameAccountAsync(string rawHandle, IVaultKeyProtector adminProtector,
        CancellationToken ct = default) => RunAsync(async token =>
    {
        string handle = HandleRules.NormalizeAndValidate(rawHandle);
        return await PublishAdminActionAsync(adminProtector, (chain, now) =>
            new ControlPayload(ControlRecordCodec.CurrentSchemaVersion, ControlRecordType.RenameHandle,
                chain.AccountId, chain.RecoveryGeneration, checked(chain.Sequence+1), chain.HeadDigest,
                chain.ProtocolFloor, chain.RecoveryPublicKey, chain.AdminPublicKey, handle,
                null,null,null,null,null,null,null,now, NoRecovery: chain.NoRecovery ? true : null), token).ConfigureAwait(false);
    }, ct);

    // DiscoveryMode 1 hides the account from handle lookup (invite-only);
    // account-ID lookup for existing contacts is unaffected.
    public Task<WitnessedDirectory> SetDiscoveryModeAsync(bool inviteOnly, IVaultKeyProtector adminProtector,
        CancellationToken ct = default) => RunAsync(async token =>
    {
        return await PublishAdminActionAsync(adminProtector, (chain, now) =>
            new ControlPayload(ControlRecordCodec.CurrentSchemaVersion, ControlRecordType.SetDiscoveryMode,
                chain.AccountId, chain.RecoveryGeneration, checked(chain.Sequence+1), chain.HeadDigest,
                chain.ProtocolFloor, chain.RecoveryPublicKey, chain.AdminPublicKey, chain.Handle,
                null,null,null,null,null,null,null,now, DiscoveryMode: inviteOnly ? 1 : 0, NoRecovery: chain.NoRecovery ? true : null), token).ConfigureAwait(false);
    }, ct);

    public Task<WitnessedDirectory> TransferAdminAsync(byte[] newAdminPublicKey, byte[] newAdminAcceptanceSignature,
        byte[] newAdminDeviceId, IVaultKeyProtector adminProtector, CancellationToken ct = default)
    {
        if (newAdminPublicKey.Length != SignaturePrimitives.MlDsa44PublicKeySize)
            throw new ArgumentException("Invalid administrator public key.", nameof(newAdminPublicKey));
        if (newAdminAcceptanceSignature.Length != SignaturePrimitives.MlDsa44SignatureSize)
            throw new ArgumentException("Invalid acceptance signature.", nameof(newAdminAcceptanceSignature));
        if (newAdminDeviceId.Length != 16)
            throw new ArgumentException("Invalid device identity.", nameof(newAdminDeviceId));
        byte[] nextKey = newAdminPublicKey.ToArray();
        byte[] nextSig = newAdminAcceptanceSignature.ToArray();
        byte[] nextDevice = newAdminDeviceId.ToArray();
        return RunAsync(token => PublishAdminActionAsync(adminProtector, (chain, now) =>
            new ControlPayload(ControlRecordCodec.CurrentSchemaVersion, ControlRecordType.TransferAdmin,
                chain.AccountId, chain.RecoveryGeneration, checked(chain.Sequence + 1), chain.HeadDigest,
                chain.ProtocolFloor, chain.RecoveryPublicKey, chain.AdminPublicKey, chain.Handle,
                null, null, nextKey, nextSig, null, null, null, now,
                NoRecovery: chain.NoRecovery ? true : null, NewAdminDeviceId: nextDevice), token), ct);
    }

    public Task<WitnessedDirectory> RevokeDeviceAsync(byte[] deviceId, IVaultKeyProtector adminProtector,
        CancellationToken ct = default, bool eraseLocal = false)
    {
        if (deviceId.Length != 16) throw new ArgumentException("Invalid device identity.", nameof(deviceId));
        byte[] target = deviceId.ToArray();
        return RunAsync(token => RevokeDeviceCoreAsync(target, adminProtector, null, eraseLocal, token), ct);
    }

    private async Task<WitnessedDirectory> RevokeDeviceCoreAsync(byte[] target,
        IVaultKeyProtector adminProtector, byte[]? adminSeed, bool eraseLocal, CancellationToken token)
    {
        var checkpoint = vault.ReadDirectoryCheckpoint();
        if (checkpoint.DeviceId.AsSpan().SequenceEqual(target))
            throw new InvalidOperationException("This action cannot revoke the approving installation itself.");
        var pending = vault.LoadPendingRevocation(target);
        if (pending is not null)
        {
            var current = await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            if (!current.OwnDeviceActive || !current.Freshness.IsCurrentFor(current.Chain, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
                throw new CryptographicException("Current device authority is unavailable.");
            var log = vault.LoadControlLog();
            if (log.Any(r => r.AsSpan().SequenceEqual(pending)) ||
                !current.Chain.ActiveDevices.Any(d => d.DeviceId.AsSpan().SequenceEqual(target)))
            {
                vault.DiscardPendingRevocation(target);
                return current;
            }
            if (SessionExpiresAtUnixSeconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                throw new InvalidOperationException("Sign in before retrying removal.");
            var candidate = ControlChainState.ReplayLog(log);
            if (!candidate.HeadDigest.AsSpan().SequenceEqual(current.Chain.HeadDigest) ||
                !Encoding.CoseControl.TryExtractUnverifiedPayload(pending, out _, out _, out byte[] raw, out _) ||
                !ControlRecordCodec.TryDecodePayload(raw, out var removal) ||
                removal.Operation != ControlRecordType.RevokeDevice || removal.RevokedDeviceId is null ||
                !removal.RevokedDeviceId.AsSpan().SequenceEqual(target) ||
                !removal.AccountId.AsSpan().SequenceEqual(candidate.AccountId))
                throw new CryptographicException("Pending removal does not match this device.");
            if (removal.PreviousDigest.AsSpan().SequenceEqual(candidate.HeadDigest))
            {
                candidate.ApplySuccessor(pending);
                token.ThrowIfCancellationRequested();
                if (!current.Freshness.IsCurrentFor(current.Chain, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
                    throw new CryptographicException("Control proof expired before submission.");
                await wire.SubmitControlRecordAsync(current.Chain.AccountId, current.Chain.HeadDigest, pending, token).ConfigureAwait(false);
                var confirmed = await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
                if (confirmed.Chain.ActiveDevices.Any(d => d.DeviceId.AsSpan().SequenceEqual(target)))
                    throw new CryptographicException("Device removal was not confirmed.");
                vault.DiscardPendingRevocation(target);
                return confirmed;
            }
            // Replace only a removal whose predecessor is in the witnessed history.
            bool superseded = removal.RecoveryGeneration < candidate.RecoveryGeneration ||
                removal.RecoveryGeneration == candidate.RecoveryGeneration && removal.Sequence <= candidate.Sequence;
            if (!superseded || !log.Any(record => SHA384.HashData(record).AsSpan().SequenceEqual(removal.PreviousDigest)))
                throw new CryptographicException("Pending removal has an unrecognized predecessor.");
            vault.DiscardPendingRevocation(target);
        }
        ControlPayload CreateRemoval(ControlChainState chain, long now) => new ControlPayload(
            ControlRecordCodec.CurrentSchemaVersion, ControlRecordType.RevokeDevice,
            chain.AccountId, chain.RecoveryGeneration, checked(chain.Sequence + 1), chain.HeadDigest,
            chain.ProtocolFloor, chain.RecoveryPublicKey, chain.AdminPublicKey, chain.Handle,
            null, target, null, null, null, null, null, now, EraseLocal: eraseLocal ? true : null, NoRecovery: chain.NoRecovery ? true : null);
        void SavePending(byte[] seed, byte[] record, ControlChainState state) =>
            vault.SavePendingRevocation(target, record);
        var updated = adminSeed is null
            ? await PublishAdminActionAsync(adminProtector, CreateRemoval, token, SavePending).ConfigureAwait(false)
            : await PublishAdminActionWithSeedAsync(adminSeed, CreateRemoval, token, SavePending).ConfigureAwait(false);
        vault.DiscardPendingRevocation(target);
        return updated;
    }

    // The caller must present and explicitly confirm the exact scanned request.
    // Directory admission is distinct from owner-group and conversation admission.
    public Task<WitnessedDeviceApproval> ApproveDeviceRequestAsync(byte[] confirmedRequest,
        IVaultKeyProtector adminProtector, CancellationToken ct = default)
    {
        byte[] request = confirmedRequest.ToArray();
        return RunAsync(token => ApproveDeviceRequestCoreAsync(request, adminProtector, token), ct);
    }

    // Runs inside the caller's gate, which can't be entered twice.
    private async Task<WitnessedDeviceApproval> ApproveDeviceRequestCoreAsync(byte[] request, IVaultKeyProtector adminProtector, CancellationToken token)
    {
        var existing = vault.LoadPendingApproval(PairingCeremony.ComputeRequestCommitment(request));
        if (existing is not null)
            return await ResumeApprovalCoreAsync(request, existing, token).ConfigureAwait(false);
        byte[]? admission = null, approval = null;
        var confirmed = await PublishAdminActionAsync(adminProtector, (chain, now) =>
        {
            var link = PairingCeremony.DecodeLinkRequest(request, now);
            if (!link.AccountId.AsSpan().SequenceEqual(chain.AccountId))
                throw new CryptographicException("Link request targets a different account.");
            using var publicKey = ECDsa.Create();
            publicKey.ImportSubjectPublicKeyInfo(link.ServiceP256PublicKey, out int consumed);
            if (consumed != link.ServiceP256PublicKey.Length || publicKey.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
                throw new CryptographicException("Invalid service public key.");
            var device = new DeviceIdentityRecord(link.DeviceId, link.DeviceLabel, link.ServiceP256PublicKey,
                link.MlsSigningMlDsa44PublicKey, link.ArchiveWriterMlDsa44PublicKey, now);
            return new ControlPayload(ControlRecordCodec.CurrentSchemaVersion, ControlRecordType.AddDevice,
                chain.AccountId, chain.RecoveryGeneration, checked(chain.Sequence+1), chain.HeadDigest,
                chain.ProtocolFloor, chain.RecoveryPublicKey, chain.AdminPublicKey, chain.Handle,
                device,null,null,null,null,null,null,now,link.MailboxCapabilityHash, NoRecovery: chain.NoRecovery ? true : null);
        }, token, (seed, record, candidate) =>
        {
            admission = SHA384.HashData(record);
            approval = PairingCeremony.EncodeAndSignApprovalReturn(seed, candidate.AccountId,
                PairingCeremony.ComputeRequestCommitment(request), candidate.RootIdentityMaterial,
                candidate.AdminPublicKey, candidate.ComputeRosterDigest(), admission, candidate.SyncEnabled);
            vault.SavePendingApproval(PairingCeremony.ComputeRequestCommitment(request), record, approval);
        }).ConfigureAwait(false);
        if (admission is null || approval is null || !confirmed.Chain.HeadDigest.AsSpan().SequenceEqual(admission))
            throw new InvalidDataException("Directory changed during approval; reconcile before continuing.");
        return new WitnessedDeviceApproval(admission, approval, confirmed);
    }

    private async Task<WitnessedDeviceApproval> ResumeApprovalCoreAsync(byte[] request, PendingApproval pending, CancellationToken ct)
    {
        var current = await RefreshDirectoryCoreAsync(ct).ConfigureAwait(false);
        var log = vault.LoadControlLog();
        if (!current.OwnDeviceActive || !current.Freshness.IsCurrentFor(current.Chain, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
            throw new CryptographicException("Current device authority is unavailable.");
        if (!log.Any(r => r.AsSpan().SequenceEqual(pending.SignedRecord)))
        {
            // Retry only the already-authorized bytes against their original
            // predecessor, while the original two-minute request is still live.
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            PairingCeremony.DecodeLinkRequest(request, now);
            if (SessionExpiresAtUnixSeconds <= now)
                throw new InvalidOperationException("Sign in before retrying approval.");
            PairingCeremony.VerifyAdmission(request, pending.ApprovalReturn, [..log,pending.SignedRecord]);
            await wire.SubmitControlRecordAsync(current.Chain.AccountId,current.Chain.HeadDigest,pending.SignedRecord,ct)
                .ConfigureAwait(false);
            current = await RefreshDirectoryCoreAsync(ct).ConfigureAwait(false);
            log = vault.LoadControlLog();
        }
        var verified=PairingCeremony.VerifyAdmission(request,pending.ApprovalReturn,log);
        if (!current.OwnDeviceActive || !current.Freshness.IsCurrentFor(verified.Chain, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
            throw new CryptographicException("Device approval is no longer current.");
        return new WitnessedDeviceApproval(verified.AdmissionDigest,pending.ApprovalReturn,current);
    }

    // Removes every other active device, one verified removal at a time. This is
    // sequential, not atomic: confirmed removals stay removed if a later one
    // fails, and PartialDeviceRevocationException reports how far it got.
    public Task<WitnessedDirectory> RevokeAllOtherDevicesAsync(IReadOnlyList<byte[]> confirmedDevices,
        IVaultKeyProtector adminProtector, CancellationToken ct = default, bool eraseLocal = false)
    {
        var confirmed = confirmedDevices.Select(id => id.ToArray()).ToArray();
        return RunAsync(token => RevokeAllOtherDevicesCoreAsync(confirmed, adminProtector, eraseLocal, token), ct);
    }

    private async Task<WitnessedDirectory> RevokeAllOtherDevicesCoreAsync(byte[][] confirmed,
        IVaultKeyProtector adminProtector, bool eraseLocal, CancellationToken token)
    {
        var checkpoint = vault.ReadDirectoryCheckpoint();
        if (checkpoint.Unavailable) throw new InvalidOperationException("Account authority unavailable.");
        byte[] own = checkpoint.DeviceId.ToArray();
        var initial = await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
        if (!initial.OwnDeviceActive ||
            !initial.Freshness.IsCurrentFor(initial.Chain, DateTimeOffset.UtcNow.ToUnixTimeSeconds()) ||
            !initial.Chain.ActiveDevices.Any(d => d.DeviceId.AsSpan().SequenceEqual(own)))
            throw new CryptographicException("Current device authority is unavailable.");
        var initialActive = initial.Chain.ActiveDevices.Select(d => d.DeviceId.ToArray()).ToArray();
        var targets = initialActive.Where(d => !d.AsSpan().SequenceEqual(own)).ToArray();
        if (!SameDevices(targets, confirmed))
            throw new PartialDeviceRevocationException(0, confirmed.Length, targets.Length, rosterChanged: true);
        if (targets.Length == 0) return initial;

        // One authorization for the whole action. The roster is checked again
        // after it, before anything is removed.
        byte[] seed = await UnwrapAdminSeedAsync(adminProtector, token).ConfigureAwait(false);
        try
        {
            var authorized = await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            if (!authorized.OwnDeviceActive ||
                !authorized.Freshness.IsCurrentFor(authorized.Chain, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
                throw new CryptographicException("Current device authority is unavailable.");
            var authorizedActive = authorized.Chain.ActiveDevices.Select(d => d.DeviceId.ToArray()).ToArray();
            if (!SameDevices(authorizedActive, initialActive))
                throw new PartialDeviceRevocationException(0, targets.Length,
                    authorizedActive.Count(d => !d.AsSpan().SequenceEqual(own)), rosterChanged: true);

            int removed = 0;
            WitnessedDirectory? current = authorized;
            foreach (byte[] target in targets)
            {
                try
                {
                    current = await RevokeDeviceCoreAsync(target, adminProtector, seed, eraseLocal, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or
                    CryptographicException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException or
                    OperationCanceledException or TimeoutException)
                {
                    throw await PartialAfterFailureAsync(own, initialActive, targets, removed, ex, token).ConfigureAwait(false);
                }
                removed++;
                var actual = current.Chain.ActiveDevices.Select(d => d.DeviceId.ToArray()).ToArray();
                if (!SameDevices(actual, ExpectedAfter(initialActive, targets, removed)))
                    throw new PartialDeviceRevocationException(removed, targets.Length,
                        actual.Count(d => !d.AsSpan().SequenceEqual(own)), rosterChanged: true);
            }
            return current!;
        }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    private async Task<PartialDeviceRevocationException> PartialAfterFailureAsync(byte[] own,
        byte[][] initialActive, byte[][] targets, int removed, Exception failure, CancellationToken token)
    {
        try
        {
            var refreshed = await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            if (!refreshed.OwnDeviceActive ||
                !refreshed.Freshness.IsCurrentFor(refreshed.Chain, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
                return new PartialDeviceRevocationException(removed, targets.Length, -1, false, failure);
            var actual = refreshed.Chain.ActiveDevices.Select(d => d.DeviceId.ToArray()).ToArray();
            // The service may have committed a removal before the reply was lost.
            int confirmed = targets.Count(target => !actual.Any(id => id.AsSpan().SequenceEqual(target)));
            return new PartialDeviceRevocationException(confirmed, targets.Length,
                actual.Count(d => !d.AsSpan().SequenceEqual(own)),
                !SameDevices(actual, ExpectedAfter(initialActive, targets, confirmed)), failure);
        }
        catch (Exception)
        {
            // The outcome is unconfirmed. Report that instead of guessing a count.
            return new PartialDeviceRevocationException(removed, targets.Length, -1, false, failure);
        }
    }

    private static byte[][] ExpectedAfter(byte[][] initialActive, byte[][] targets, int removed) =>
        initialActive.Where(d => !targets.Take(removed).Any(t => t.AsSpan().SequenceEqual(d))).ToArray();

    private static bool SameDevices(IReadOnlyList<byte[]> actual, IReadOnlyCollection<byte[]> expected)
    {
        if (actual.Count != expected.Count) return false;
        var expectedHex = new HashSet<string>(expected.Select(d => Convert.ToHexString(d)));
        return actual.All(d => expectedHex.Contains(Convert.ToHexString(d)));
    }

    private async Task<WitnessedDirectory> PublishAdminActionAsync(IVaultKeyProtector protector,
        Func<ControlChainState,long,ControlPayload> createPayload, CancellationToken ct,
        Action<byte[],byte[],ControlChainState>? onSigned = null)
    {
        // Prompt before fetching the 30-second proof: human confirmation must
        // not consume the freshness window.
        byte[] seed = await UnwrapAdminSeedAsync(protector, ct).ConfigureAwait(false);
        try
        {
            return await PublishAdminActionWithSeedAsync(seed, createPayload, ct, onSigned).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    private async Task<byte[]> UnwrapAdminSeedAsync(IVaultKeyProtector protector, CancellationToken ct)
    {
        if (SessionExpiresAtUnixSeconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new InvalidOperationException("Sign in before approving an account change.");
        if (!protector.ProbeQualification().CanProtectPrivateKeys)
            throw new CryptographicException("Administrator key custody unavailable.");

        var account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account not initialized.");
        byte[] wrapped, context;
        try
        {
            if (!account.IsApprovingDevice || account.WrappedAdminPrivateSeed is not { Length: > 0 } ||
                account.IsRetired || account.IsFrozenEquivocation)
                throw new InvalidOperationException("Approving device required.");
            wrapped = account.WrappedAdminPrivateSeed.ToArray();
            context = [.. "yinwyr-admin-v1"u8, .. account.AccountId, .. account.OwnDeviceId];
        }
        finally { ClearAccountSecrets(account); }
        return await protector.UnwrapAsync(wrapped, context, ct).ConfigureAwait(false);
    }

    // The seed is borrowed from the caller, who zeroes it. Verify it against the
    // witnessed current authority, not a possibly stale local administrator.
    private async Task<WitnessedDirectory> PublishAdminActionWithSeedAsync(byte[] seed,
        Func<ControlChainState,long,ControlPayload> createPayload, CancellationToken ct,
        Action<byte[],byte[],ControlChainState>? onSigned = null)
    {
        if (SessionExpiresAtUnixSeconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new InvalidOperationException("Sign in before approving an account change.");
        byte[] record;
        WitnessedDirectory current;
        current = await RefreshDirectoryCoreAsync(ct).ConfigureAwait(false);
        var chain = current.Chain;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (!current.OwnDeviceActive || !current.Freshness.IsCurrentFor(chain, now) ||
            !SignaturePrimitives.DerivePublicKey(SignatureAlgorithmKind.MlDsa44, seed).AsSpan().SequenceEqual(chain.AdminPublicKey))
            throw new CryptographicException("Current administrator authority could not be verified.");

        record = ControlRecordCodec.SignAdminAction(seed, createPayload(chain, now));
        // Validate locally without mutating the state to which the proof is bound.
        var candidate = ControlChainState.ReplayLog(vault.LoadControlLog());
        if (!candidate.HeadDigest.AsSpan().SequenceEqual(chain.HeadDigest))
            throw new InvalidDataException("Local control state changed.");
        candidate.ApplySuccessor(record);
        onSigned?.Invoke(seed, record, candidate);

        ct.ThrowIfCancellationRequested();
        if (!current.Freshness.IsCurrentFor(current.Chain, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
            throw new CryptographicException("Control proof expired before submission.");
        await wire.SubmitControlRecordAsync(current.Chain.AccountId, current.Chain.HeadDigest, record, ct).ConfigureAwait(false);
        var confirmed = await RefreshDirectoryCoreAsync(ct).ConfigureAwait(false);
        if (!vault.LoadControlLog().Any(r => r.AsSpan().SequenceEqual(record)))
            throw new InvalidDataException("Server acknowledgement is not present in the witnessed directory.");
        return confirmed;
    }
}
