using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Identity;

public sealed record AccountDeletionEligibility(bool CanDelete, bool IsApprovingDevice, bool RequiresSignIn, string? BlockedReason);

public sealed partial class AccountLifecycle
{
    public Task<AccountDeletionEligibility> GetAccountDeletionEligibilityAsync(CancellationToken ct = default) => RunAsync(token =>
    {
        token.ThrowIfCancellationRequested();
        if (!vault.HasAccount())
            return Task.FromResult(new AccountDeletionEligibility(false, false, false, "No account is signed in on this device."));
        var account = vault.LoadAccountState();
        var enrollment = vault.LoadEnrollment();
        if (account is null || enrollment is null)
            return Task.FromResult(new AccountDeletionEligibility(false, false, false, "Local account data is incomplete."));
        try
        {
            if (account.IsRetired)
                return Task.FromResult(new AccountDeletionEligibility(false, account.IsApprovingDevice, false, "This account is already closed."));
            if (account.IsFrozenEquivocation)
                return Task.FromResult(new AccountDeletionEligibility(false, account.IsApprovingDevice, false, "Account authority is unavailable."));
            if (!account.IsApprovingDevice || account.WrappedAdminPrivateSeed is not { Length: > 0 })
                return Task.FromResult(new AccountDeletionEligibility(
                    false,
                    false,
                    SessionExpiresAtUnixSeconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    "Use your approving device to delete this account."));
            if (!enrollment.IsConfirmed)
                return Task.FromResult(new AccountDeletionEligibility(false, true, true, "Finish setting up this account first."));
            bool requiresSignIn = SessionExpiresAtUnixSeconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return Task.FromResult(new AccountDeletionEligibility(true, true, requiresSignIn, null));
        }
        finally
        {
            ClearAccountSecrets(account);
            CryptographicOperations.ZeroMemory(enrollment.InboxWriteCapability);
        }
    }, ct);

    public async Task<bool> CanRetireAccountAsync(CancellationToken ct = default)
    {
        var eligibility = await GetAccountDeletionEligibilityAsync(ct).ConfigureAwait(false);
        return eligibility.CanDelete;
    }

    // Signs and submits op=8 (RetireAccount) on the approving device. The Worker
    // retires the account, hides its handle, and queues remote storage cleanup.
    // The signed record remains available so contacts can verify closure.
    public Task<bool> RetireAccountAsync(IVaultKeyProtector adminProtector, string? password = null,
        CancellationToken ct = default) => RunAsync(async token =>
    {
        var preAccount = vault.LoadAccountState() ?? throw new InvalidOperationException("Account not initialized.");
        try
        {
            if (preAccount.IsRetired && !preAccount.IsFrozenEquivocation && HasWitnessedClosureLocally())
            {
                ClearSession();
                return true;
            }
            if (!preAccount.IsApprovingDevice || preAccount.WrappedAdminPrivateSeed is not { Length: > 0 } ||
                preAccount.IsRetired || preAccount.IsFrozenEquivocation)
                throw new InvalidOperationException("Approving device required to delete this account.");
        }
        finally { ClearAccountSecrets(preAccount); }

        long nowCheck = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (SessionExpiresAtUnixSeconds <= nowCheck)
        {
            // An earlier request may have closed the account before this app stopped. Nobody can sign in to it any more.
            if (await IsAccountClosedAsync(token).ConfigureAwait(false))
            {
                ClearSession();
                return true;
            }
            if (string.IsNullOrEmpty(password))
                throw new SessionExpiredException();
            // Re-enter already-held gate directly via internal sign-in helper.
            var enrollment = vault.LoadEnrollment() ?? throw new InvalidOperationException("No local account enrollment.");
            if (!enrollment.IsConfirmed || enrollment.ServiceOrigin != serviceOrigin)
                throw new InvalidOperationException("Sign in again before deleting this account.");
            var signInAccount = vault.LoadAccountState() ?? throw new InvalidDataException("Missing local identity.");
            byte[] passwordKey = [];
            try
            {
                RequireActive(signInAccount);
                AccountPasswordCheck check = AccountPassword.Validate(password);
                if (!check.IsValid) throw new ArgumentException(check.ErrorMessage, nameof(password));
                passwordKey = await Task.Run(() => AccountPassword.DeriveKey(password, enrollment.PasswordSalt), token)
                    .ConfigureAwait(false);
                using var device = OpenDeviceKey(signInAccount);
                var challenge = await wire.BeginSignInAsync(signInAccount.AccountId, token).ConfigureAwait(false);
                var signedIn = await wire.CompleteSignInAsync(challenge, signInAccount.AccountId, signInAccount.OwnDeviceId,
                    passwordKey, device, token).ConfigureAwait(false);
                Activate(signInAccount, enrollment, signedIn, true, token);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(passwordKey);
                CryptographicOperations.ZeroMemory(enrollment.InboxWriteCapability);
                ClearAccountSecrets(signInAccount);
            }
        }

        if (!adminProtector.ProbeQualification().CanProtectPrivateKeys)
            throw new CryptographicException("Administrator key custody unavailable.");

        var account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account not initialized.");
        byte[]? wrappedAdmin = null;
        byte[] adminContext = [];
        try
        {
            if (!account.IsApprovingDevice || account.WrappedAdminPrivateSeed is not { Length: > 0 } ||
                account.IsRetired || account.IsFrozenEquivocation)
                throw new InvalidOperationException("Approving device required to delete this account.");
            wrappedAdmin = account.WrappedAdminPrivateSeed.ToArray();
            adminContext = [.. "yinwyr-admin-v1"u8, .. account.AccountId, .. account.OwnDeviceId];
        }
        finally
        {
            ClearAccountSecrets(account);
        }

        byte[] seed = await adminProtector.UnwrapAsync(wrappedAdmin, adminContext, token).ConfigureAwait(false);
        byte[] record;
        WitnessedDirectory current;
        try
        {
            current = await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            var chain = current.Chain;
            if (chain.IsRetired)
            {
                // A previous op=8 already retired the account (e.g. reply dropped on the network).
                ClearSession();
                return true;
            }
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (!current.OwnDeviceActive || !current.Freshness.IsCurrentFor(chain, now) ||
                !SignaturePrimitives.DerivePublicKey(SignatureAlgorithmKind.MlDsa44, seed).AsSpan().SequenceEqual(chain.AdminPublicKey))
                throw new CryptographicException("Current administrator authority could not be verified.");

            var payload = new ControlPayload(
                ControlRecordCodec.CurrentSchemaVersion,
                ControlRecordType.RetireAccount,
                chain.AccountId,
                chain.RecoveryGeneration,
                checked(chain.Sequence + 1),
                chain.HeadDigest,
                chain.ProtocolFloor,
                chain.RecoveryPublicKey,
                chain.AdminPublicKey,
                chain.Handle,
                null, null, null, null, null, null, null,
                now, NoRecovery: chain.NoRecovery ? true : null);
            record = ControlRecordCodec.SignAdminAction(seed, payload);
            var candidate = ControlChainState.ReplayLog(vault.LoadControlLog());
            if (!candidate.HeadDigest.AsSpan().SequenceEqual(chain.HeadDigest))
                throw new InvalidDataException("Local control state changed.");
            _ = candidate.ApplySuccessor(record);
            if (!candidate.IsRetired)
                throw new CryptographicException("Retirement control record did not retire the account.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
            CryptographicOperations.ZeroMemory(wrappedAdmin);
            CryptographicOperations.ZeroMemory(adminContext);
        }

        token.ThrowIfCancellationRequested();
        if (!current.Freshness.IsCurrentFor(current.Chain, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
            throw new CryptographicException("Control proof expired before submission.");

        try
        {
            await wire.SubmitControlRecordAsync(current.Chain.AccountId, current.Chain.HeadDigest, record, token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
        {
            // A lost reply may follow a committed retirement. Confirm the exact record before local erase.
            if (!await ConfirmSubmittedRetirementAsync(record, token).ConfigureAwait(false)) throw;
            ClearSession();
            return true;
        }
        ClearSession();
        // Best-effort local witnessed refresh so local checkpoint sees IsRetired=true.
        // If the witness is unreachable at this exact moment, retirement on the server
        // has already succeeded and the caller will wipe this device next.
        try
        {
            using var witnessBudget = CancellationTokenSource.CreateLinkedTokenSource(token);
            witnessBudget.CancelAfter(TimeSpan.FromSeconds(3));
            await RefreshDirectoryCoreAsync(witnessBudget.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            // Server already accepted op=8; local wipe proceeds unconditionally.
        }
        return true;
    }, ct);

    private async Task<bool> ConfirmSubmittedRetirementAsync(byte[] record, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var verified = await RefreshDirectoryCoreAsync(budget.Token).ConfigureAwait(false);
            return verified.Chain.IsRetired && verified.Chain.HeadDigest.AsSpan().SequenceEqual(SHA384.HashData(record));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or
            InvalidDataException or InvalidOperationException or CryptographicException or OperationCanceledException)
        {
            return false;
        }
    }

    // Revokes ONLY this device's server access using its registered ECDSA P-256 key.
    // Works even when signed out or locked; never deletes the online account.
    public Task<bool> RevokeOwnDeviceAccessAsync(CancellationToken ct = default) => RunAsync(async token =>
    {
        var account = vault.LoadAccountState();
        if (account is null) return false;
        try
        {
            if (account.IsRetired || account.AccountId.Length != 32 ||
                account.OwnDeviceId.Length != 16 || account.ServiceP256PrivateKey.Length == 0)
                return false;
            using var device = OpenDeviceKey(account);
            var challenge = await wire.BeginRevokeOwnDeviceChallengeAsync(account.AccountId, token).ConfigureAwait(false);
            return await wire.CompleteRevokeOwnDeviceAsync(challenge, account.AccountId, account.OwnDeviceId, device, token)
                .ConfigureAwait(false);
        }
        finally
        {
            ClearSession();
            ClearAccountSecrets(account);
        }
    }, ct);

    // Emergency locked-screen revocation using an extracted device identity tuple,
    // bounded by timeout so offline or unreachable networks never stall a panic wipe.
    public static async Task<bool> TryRevokeOwnDeviceAccessAsync(Uri serviceBaseUri, byte[] accountId,
        byte[] deviceId, byte[] serviceP256PrivateKey, TimeSpan timeout,
        HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        if (accountId.Length != 32 || deviceId.Length != 16 || serviceP256PrivateKey.Length == 0)
            return false;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            using var wireClient = new YinwyrWireClient(serviceBaseUri, handler);
            using var device = ECDsa.Create();
            device.ImportPkcs8PrivateKey(serviceP256PrivateKey, out int read);
            if (read != serviceP256PrivateKey.Length) return false;
            var challenge = await wireClient.BeginRevokeOwnDeviceChallengeAsync(accountId, cts.Token).ConfigureAwait(false);
            return await wireClient.CompleteRevokeOwnDeviceAsync(challenge, accountId, deviceId, device, cts.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or CryptographicException or InvalidDataException or InvalidOperationException)
        {
            return false;
        }
    }

    // Clears in-memory session state (and optionally revokes this device online
    // within a short bounded timeout) before the caller disposes the lifecycle and
    // destroys the local vault and app artifacts.
    public async Task<bool> EraseLocalVaultAndSignOutAsync(bool revokeOnlineFirst = true,
        TimeSpan? onlineTimeout = null, CancellationToken ct = default)
    {
        bool revokedOnline = false;
        if (revokeOnlineFirst && vault.HasAccount())
        {
            try
            {
                using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
                bounded.CancelAfter(onlineTimeout ?? TimeSpan.FromSeconds(2.5));
                revokedOnline = await RevokeOwnDeviceAccessAsync(bounded.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or CryptographicException or InvalidDataException or InvalidOperationException)
            {
                revokedOnline = false;
            }
        }
        ClearSession();
        return revokedOnline;
    }
}
