using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Identity;

// The service session is missing or expired. Callers that can queue work
// locally (pending sends) treat this like a network outage; the message for
// UI surfaces that cannot queue stays the sign-in prompt.
public sealed class SessionExpiredException : InvalidOperationException
{
    public SessionExpiredException() : base("Sign in before using the service.") { }
}

// The recovery key itself is wrong; the message is meant for people.
public sealed class RecoveryKeyRefusedException(string message) : CryptographicException(message);

// The saved safety code is not the one the directory publishes. Nothing is sealed to it, and the
// person clears it by comparing the current code, which is why this is its own type.
public sealed class ContactIdentityMismatchException(string message) : CryptographicException(message);

// Owns one unlocked installation and its in-memory service session. The host must
// drain its workspace writers and network consumers before disposing this owner.
public sealed partial class AccountLifecycle : IAsyncDisposable
{
    private readonly EncryptedVault vault;
    private readonly YinwyrWireClient wire;
    private readonly HttpFreshnessWitness? witness;
    private readonly string serviceOrigin;
    private readonly bool allowUnqualifiedRecovery;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly OwnerDeviceSync sync;
    private readonly CancellationTokenSource closing = new();
    private readonly CancellationToken lifetime;
    private int closed;
    private long sessionExpiry;

    public AccountLifecycle(EncryptedVault vault, YinwyrWireClient wire, string serviceOrigin,
        HttpFreshnessWitness? witness = null)
        : this(vault, wire, serviceOrigin, witness, allowUnqualifiedRecovery: false)
    {
    }

    internal AccountLifecycle(EncryptedVault vault, YinwyrWireClient wire, string serviceOrigin,
        HttpFreshnessWitness? witness, bool allowUnqualifiedRecovery)
    {
        if (!Uri.TryCreate(serviceOrigin, UriKind.Absolute, out var origin) ||
            origin.Scheme != Uri.UriSchemeHttps || origin.UserInfo.Length != 0 ||
            serviceOrigin != origin.GetLeftPart(UriPartial.Authority) ||
            Uri.CheckHostName(origin.IdnHost) != UriHostNameType.Dns ||
            wire.ServiceEndpoint.GetLeftPart(UriPartial.Authority) != serviceOrigin)
            throw new ArgumentException("A stable HTTPS service origin is required.", nameof(serviceOrigin));
        this.vault = vault;
        this.wire = wire;
        this.witness = witness;
        this.serviceOrigin = serviceOrigin;
        this.allowUnqualifiedRecovery = allowUnqualifiedRecovery;
        sync = new OwnerDeviceSync(this, vault, wire);
        lifetime = closing.Token;
    }

    public event Action<FreshnessStatus, string>? FreshnessAlert;

    public long SessionExpiresAtUnixSeconds => Interlocked.Read(ref sessionExpiry);
    private const int SessionRenewalLeadSeconds = 30;
    public bool SessionApproachingExpiry =>
        SessionExpiresAtUnixSeconds is > 0 && SessionExpiresAtUnixSeconds <=
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() + SessionRenewalLeadSeconds;

    public Task RegisterAsync(string rawHandle, string displayName, string deviceLabel, string password,
        IVaultKeyProtector adminProtector, Func<string, CancellationToken, Task<bool>> confirmRecoverySaved,
        CancellationToken ct = default, bool enableRecoveryKey = true) => RunAsync(async token =>
    {
        if (vault.HasAccount() || vault.HasPendingDeviceLink())
            throw new InvalidOperationException("This installation already has an identity.");
        AccountPasswordCheck passwordCheck = AccountPassword.Validate(password);
        if (!passwordCheck.IsValid) throw new ArgumentException(passwordCheck.ErrorMessage, nameof(password));
        var qualification = adminProtector.ProbeQualification();
        if (!qualification.CanProtectPrivateKeys)
            throw new CryptographicException("Protected administrator key custody is unavailable.");

        string handle = HandleRules.NormalizeAndValidate(rawHandle);
        string label = HandleRules.SanitizeDisplayText(deviceLabel, 64);
        if (label.Length == 0) throw new ArgumentException("A device label is required.", nameof(deviceLabel));
        string name = HandleRules.ValidateDisplayName(displayName, 64);
        if (name.Length == 0) name = handle;
        byte[] accountId = RandomNumberGenerator.GetBytes(32);
        byte[] deviceId = RandomNumberGenerator.GetBytes(16);
        byte[] capability = RandomNumberGenerator.GetBytes(32);
        byte[] passwordSalt = RandomNumberGenerator.GetBytes(AccountPassword.SaltLength);
        byte[] recovery = [], admin = [], mls = [], archive = [], servicePrivate = [], passwordKey = [];
        try
        {
            byte[] recoveryPublic = [], adminPublic, mlsPublic, archivePublic;
            if (enableRecoveryKey)
                (recovery, recoveryPublic) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            (admin, adminPublic) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            (mls, mlsPublic) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            (archive, archivePublic) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            using var service = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            servicePrivate = service.ExportPkcs8PrivateKey();
            byte[] servicePublic = service.ExportSubjectPublicKeyInfo();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var device = new DeviceIdentityRecord(deviceId, label, servicePublic, mlsPublic, archivePublic, now);
            byte[] genesis = enableRecoveryKey
                ? ControlRecordCodec.SignGenesis(recovery, recoveryPublic, accountId, adminPublic, handle, device, now)
                : ControlRecordCodec.SignGenesisNoRecovery(admin, adminPublic, accountId, handle, device, now);
            var chain = ControlChainState.FromGenesis(genesis);
            if (enableRecoveryKey)
            {
                if (!await confirmRecoverySaved(RecoveryKeyCodec.Encode(accountId, serviceOrigin, recoveryPublic, recovery), token)
                        .ConfigureAwait(false))
                    throw new OperationCanceledException("Recovery record was not confirmed.");
                CryptographicOperations.ZeroMemory(recovery);
            }
            token.ThrowIfCancellationRequested();

            byte[] adminContext = [.. "yinwyr-admin-v1"u8, .. accountId, .. deviceId];
            byte[] wrappedAdmin = await adminProtector.WrapAsync(admin, adminContext, token).ConfigureAwait(false);
            CryptographicOperations.ZeroMemory(admin);
            token.ThrowIfCancellationRequested();
            byte[] capabilityHash = SHA256.HashData(capability);
            var account = new StoredAccountState(accountId, handle, name, deviceId, true,
                servicePrivate, servicePublic, mls, mlsPublic, archive, archivePublic, wrappedAdmin,
                chain.HeadDigest, 1, 0, 0, 0, false, false);
            var enrollment = new StoredEnrollment(serviceOrigin, passwordSalt, AccountPassword.KdfIterations,
                capability, false, true);
            vault.SavePendingEnrollment(account, genesis, enrollment);
            token.ThrowIfCancellationRequested();
            passwordKey = await Task.Run(() => AccountPassword.DeriveKey(password, passwordSalt), token).ConfigureAwait(false);
            try
            {
                var challenge = await wire.BeginEnrollmentAsync(accountId, genesis, capabilityHash,
                    passwordKey, passwordSalt, AccountPassword.KdfIterations, token).ConfigureAwait(false);
                var session = await wire.CompleteEnrollmentAsync(challenge, genesis, capabilityHash,
                    passwordKey, passwordSalt, AccountPassword.KdfIterations, service, token).ConfigureAwait(false);
                Activate(account, enrollment, session, true, token);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                // Definite server rejection (e.g. username taken or on hold) means nothing committed remotely.
                // Never discard on timeouts or network errors, because enrollment may have succeeded.
                vault.DiscardPendingEnrollment();
                throw;
            }
        }
        finally
        {
            foreach (byte[] secret in new[] { recovery, admin, mls, archive, servicePrivate, capability, passwordKey })
                CryptographicOperations.ZeroMemory(secret);
        }
        return true;
    }, ct);

    // Password sign-in is needed after explicit sign-out or a fresh session on
    // this device. The password never leaves the client; only its stretched key does.
    public Task<bool> SignInAsync(string password, CancellationToken ct = default) => RunAsync(async token =>
    {
        var enrollment = vault.LoadEnrollment() ?? throw new InvalidOperationException("No local account enrollment.");
        if (enrollment.ServiceOrigin != serviceOrigin)
            throw new CryptographicException("Account belongs to a different service origin.");
        var account = vault.LoadAccountState() ?? throw new InvalidDataException("Missing local identity.");
        byte[] passwordKey = [];
        try
        {
            if (account.IsRetired && HasWitnessedClosureLocally())
                throw new DeviceRemovedException("This account was closed.");
            if (account.IsRetired || account.IsFrozenEquivocation) ClearSession();
            RequireActive(account);
            AccountPasswordCheck check = AccountPassword.Validate(password);
            if (!check.IsValid) throw new ArgumentException(check.ErrorMessage, nameof(password));
            passwordKey = await Task.Run(() => AccountPassword.DeriveKey(password, enrollment.PasswordSalt), token)
                .ConfigureAwait(false);
            using var device = OpenDeviceKey(account);
            if (!enrollment.IsConfirmed)
            {
                var log = vault.LoadControlLog();
                if (log.Count == 0) throw new InvalidDataException("Pending enrollment has no signed genesis.");
                byte[] genesis = log[^1];
                byte[] capabilityHash = SHA256.HashData(enrollment.InboxWriteCapability);
                if (!CoseControl.TryExtractUnverifiedPayload(genesis, out _, out _, out byte[] raw, out _) ||
                    !ControlRecordCodec.TryDecodePayload(raw, out var payload))
                    throw new InvalidDataException("Pending enrollment record is invalid.");
                if (payload.Operation == ControlRecordType.RecoveryReset)
                {
                    // Sign-in can resolve a lost reply after recovery committed. It cannot submit another reset.
                    var recovered = await ReadConfirmedRecoveryAsync(token).ConfigureAwait(false);
                    try
                    {
                        var existingSession = await SendPasswordAsync().ConfigureAwait(false);
                        Activate(recovered, enrollment, existingSession, true, token);
                        vault.SetEnrollmentPrivacy(true);
                    }
                    finally { ClearAccountSecrets(recovered); }
                    return true;
                }
                var challenge = await wire.BeginEnrollmentAsync(account.AccountId, genesis, capabilityHash,
                    passwordKey, enrollment.PasswordSalt, enrollment.PasswordIterations, token).ConfigureAwait(false);
                var session = await wire.CompleteEnrollmentAsync(challenge, genesis, capabilityHash, passwordKey,
                    enrollment.PasswordSalt, enrollment.PasswordIterations, device, token).ConfigureAwait(false);
                Activate(account, enrollment, session, true, token);
                return true;
            }

            async Task<AccountSession> SendPasswordAsync()
            {
                var challenge = await wire.BeginSignInAsync(account.AccountId, token).ConfigureAwait(false);
                return await wire.CompleteSignInAsync(challenge, account.AccountId, account.OwnDeviceId, passwordKey, device, token)
                    .ConfigureAwait(false);
            }
            AccountSession signedIn;
            try { signedIn = await SendPasswordAsync().ConfigureAwait(false); }
            catch (PasswordRefusedException ex) when (!ex.CurrentSalt.AsSpan().SequenceEqual(enrollment.PasswordSalt))
            {
                // The password was reset on another device, which also changed the salt.
                enrollment = enrollment with { PasswordSalt = ex.CurrentSalt };
                vault.UpdatePasswordParameters(enrollment.PasswordSalt, enrollment.PasswordIterations);
                CryptographicOperations.ZeroMemory(passwordKey);
                passwordKey = await Task.Run(() => AccountPassword.DeriveKey(password, enrollment.PasswordSalt), token)
                    .ConfigureAwait(false);
                signedIn = await SendPasswordAsync().ConfigureAwait(false);
            }
            Activate(account, enrollment, signedIn, true, token);
            return true;
        }
        catch (HttpRequestException ex) when (enrollment.IsConfirmed && IsUnexplainedRefusal(ex))
        {
            if (await IsAccountClosedAsync(token).ConfigureAwait(false)) throw new DeviceRemovedException("This account was closed.");
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordKey);
            ClearAccountSecrets(account);
        }
    }, ct);

    // Replaces a forgotten service password directly from the Alpha approving device
    // using its protected administrator key and device key. No recovery phrase needed.
    // Returns a warning message when revokeOtherDevices was requested but did not remove every device.
    public Task<string?> ResetPasswordWithAlphaAsync(string newPassword, IVaultKeyProtector adminProtector,
        bool revokeOtherDevices = false, CancellationToken ct = default) => RunAsync(async token =>
    {
        var enrollment = vault.LoadEnrollment() ?? throw new InvalidOperationException("No local account enrollment.");
        if (!enrollment.IsConfirmed) throw new InvalidOperationException("Finish setting up this account first.");
        if (enrollment.ServiceOrigin != serviceOrigin)
            throw new CryptographicException("Account belongs to a different service origin.");
        AccountPasswordCheck check = AccountPassword.Validate(newPassword);
        if (!check.IsValid) throw new ArgumentException(check.ErrorMessage, nameof(newPassword));
        if (!adminProtector.ProbeQualification().CanProtectPrivateKeys)
            throw new CryptographicException("Administrator key custody unavailable.");

        var account = vault.LoadAccountState() ?? throw new InvalidDataException("Missing local identity.");
        byte[] passwordKey = [], adminSeed = [], wrappedAdmin = [], adminContext = [], passwordSalt = [];
        try
        {
            RequireActive(account);
            if (!account.IsApprovingDevice || account.WrappedAdminPrivateSeed is not { Length: > 0 })
                throw new InvalidOperationException("Use your Alpha device to reset your password.");
            wrappedAdmin = account.WrappedAdminPrivateSeed.ToArray();
            adminContext = [.. "yinwyr-admin-v1"u8, .. account.AccountId, .. account.OwnDeviceId];
            adminSeed = await adminProtector.UnwrapAsync(wrappedAdmin, adminContext, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            passwordSalt = RandomNumberGenerator.GetBytes(AccountPassword.SaltLength);
            passwordKey = await Task.Run(() => AccountPassword.DeriveKey(newPassword, passwordSalt), token).ConfigureAwait(false);
            using var device = OpenDeviceKey(account);
            byte[] binding = AlphaPasswordResetBinding.Compute(account.AccountId, account.OwnDeviceId, passwordSalt,
                AccountPassword.KdfIterations, passwordKey);
            var challenge = await wire.BeginAlphaPasswordResetAsync(account.AccountId, binding, token).ConfigureAwait(false);
            byte[] adminSignature = SignaturePrimitives.Sign(SignatureAlgorithmKind.MlDsa44, adminSeed,
                AlphaPasswordResetBinding.AdminProofMessage(challenge, binding));
            byte[] deviceSignature = device.SignData(AlphaPasswordResetBinding.DeviceProofMessage(challenge, binding),
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            var session = await wire.CompleteAlphaPasswordResetAsync(challenge, account.AccountId, account.OwnDeviceId,
                passwordKey, passwordSalt, AccountPassword.KdfIterations, adminSignature, deviceSignature, token)
                .ConfigureAwait(false);
            vault.UpdatePasswordParameters(passwordSalt, AccountPassword.KdfIterations);
            var updated = new StoredEnrollment(enrollment.ServiceOrigin, passwordSalt, AccountPassword.KdfIterations,
                enrollment.InboxWriteCapability, true, true);
            Activate(account, updated, session, true, token);
            if (!revokeOtherDevices) return null;

            return await RevokeOthersWithSeedAsync(account.OwnDeviceId, adminProtector, adminSeed, token)
                .ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordKey);
            CryptographicOperations.ZeroMemory(adminSeed);
            CryptographicOperations.ZeroMemory(wrappedAdmin);
            ClearAccountSecrets(account);
        }
    }, ct);

    private async Task<string?> RevokeOthersWithSeedAsync(byte[] ownDeviceId, IVaultKeyProtector adminProtector,
        byte[] adminSeed, CancellationToken token)
    {
        try
        {
            var initial = await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            if (!initial.OwnDeviceActive ||
                !initial.Freshness.IsCurrentFor(initial.Chain, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
                return "Password reset. Couldn't confirm removal of other devices.";
            var initialActive = initial.Chain.ActiveDevices.Select(d => d.DeviceId.ToArray()).ToArray();
            var targets = initialActive.Where(d => !d.AsSpan().SequenceEqual(ownDeviceId)).ToArray();
            int removed = 0;
            foreach (byte[] target in targets)
            {
                try
                {
                    var current = await RevokeDeviceCoreAsync(target, adminProtector, adminSeed, false, token).ConfigureAwait(false);
                    removed++;
                    var actual = current.Chain.ActiveDevices.Select(d => d.DeviceId.ToArray()).ToArray();
                    if (!SameDevices(actual, ExpectedAfter(initialActive, targets, removed)))
                        return $"Password reset. Removed {removed} of {targets.Length} other devices.";
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or
                    CryptographicException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException or
                    OperationCanceledException or TimeoutException)
                {
                    var partial = await PartialAfterFailureAsync(ownDeviceId, initialActive, targets, removed, ex, token)
                        .ConfigureAwait(false);
                    return "Password reset. " + partial.Message;
                }
            }
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or
            CryptographicException or InvalidDataException or OperationCanceledException or TimeoutException)
        {
            return "Password reset. Couldn't confirm removal of other devices.";
        }
    }

    // The recovery key can replace a forgotten service password from an active
    // local installation. It does not unlock or replace the local vault key.
    public Task<bool> ResetPasswordAsync(string recoveryRecord, string newPassword, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            var enrollment = vault.LoadEnrollment() ?? throw new InvalidOperationException("No local account enrollment.");
            if (!enrollment.IsConfirmed) throw new InvalidOperationException("Finish setting up this account first.");
            if (enrollment.ServiceOrigin != serviceOrigin)
                throw new CryptographicException("Account belongs to a different service origin.");
            AccountPasswordCheck check = AccountPassword.Validate(newPassword);
            if (!check.IsValid) throw new ArgumentException(check.ErrorMessage, nameof(newPassword));
            if (!RecoveryKeyCodec.TryDecode(recoveryRecord, serviceOrigin, out var decoded) || decoded is null)
                throw new RecoveryKeyRefusedException("That recovery key isn't valid for this account.");
            var account = vault.LoadAccountState() ?? throw new InvalidDataException("Missing local identity.");
            byte[] passwordKey = [], recoverySeed = [], passwordSalt = [];
            try
            {
                using (decoded)
                {
                    if (!decoded.AccountId.AsSpan().SequenceEqual(account.AccountId))
                        throw new RecoveryKeyRefusedException("That recovery key belongs to another account.");
                    var chain = ControlChainState.ReplayLog(vault.LoadControlLog());
                    byte[] recoveryPublic = SignaturePrimitives.DerivePublicKey(SignatureAlgorithmKind.MlDsa44, decoded.RecoverySeed);
                    if (!recoveryPublic.AsSpan().SequenceEqual(chain.RecoveryPublicKey))
                        throw new RecoveryKeyRefusedException("That recovery key doesn't match this account.");
                    recoverySeed = decoded.RecoverySeed.ToArray();
                }
                RequireActive(account);
                passwordSalt = RandomNumberGenerator.GetBytes(AccountPassword.SaltLength);
                passwordKey = await Task.Run(() => AccountPassword.DeriveKey(newPassword, passwordSalt), token).ConfigureAwait(false);
                using var device = OpenDeviceKey(account);
                byte[] binding = PasswordResetBinding.Compute(account.AccountId, account.OwnDeviceId, passwordSalt,
                    AccountPassword.KdfIterations, passwordKey);
                var challenge = await wire.BeginPasswordResetAsync(account.AccountId, binding, token).ConfigureAwait(false);
                byte[] recoverySignature = SignaturePrimitives.Sign(SignatureAlgorithmKind.MlDsa44, recoverySeed,
                    PasswordResetBinding.RecoveryProofMessage(challenge, binding));
                byte[] deviceSignature = device.SignData(PasswordResetBinding.DeviceProofMessage(challenge, binding),
                    HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
                var session = await wire.CompletePasswordResetAsync(challenge, account.AccountId, account.OwnDeviceId,
                    passwordKey, passwordSalt, AccountPassword.KdfIterations, recoverySignature, deviceSignature, token)
                    .ConfigureAwait(false);
                vault.UpdatePasswordParameters(passwordSalt, AccountPassword.KdfIterations);
                var updated = new StoredEnrollment(enrollment.ServiceOrigin, passwordSalt, AccountPassword.KdfIterations,
                    enrollment.InboxWriteCapability, true, true);
                Activate(account, updated, session, true, token);
                return true;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(passwordKey);
                CryptographicOperations.ZeroMemory(recoverySeed);
                ClearAccountSecrets(account);
            }
        }, ct);
    // The registered device key renews its own short session so a signed-in user
    // stays signed in until explicit sign-out or device revocation.
    public Task<bool> RenewSessionAsync(CancellationToken ct = default) => RunAsync(async token =>
    {
        var enrollment = vault.LoadEnrollment() ?? throw new InvalidOperationException("No local account enrollment.");
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long expires = SessionExpiresAtUnixSeconds;
        if (expires > now + SessionRenewalLeadSeconds && enrollment is { IsConfirmed: true, StaySignedIn: true })
            return true;
        if (expires <= now) ClearSession();
        var account = vault.LoadAccountState() ?? throw new InvalidDataException("Missing local identity.");
        try
        {
            // Removal also ends "stay signed in", so it's checked first: asking for a sign-in would not help.
            if (account.IsRetired && HasWitnessedClosureLocally())
                throw new DeviceRemovedException("This account was closed.");
            RequireActive(account);
            if (!enrollment.IsConfirmed || !enrollment.StaySignedIn) return false;
            if (enrollment.ServiceOrigin != serviceOrigin)
                throw new CryptographicException("Account belongs to a different service origin.");
            using var device = OpenDeviceKey(account);
            var session = await wire.RenewSessionAsync(account.AccountId, account.OwnDeviceId, device, token)
                .ConfigureAwait(false);
            Activate(account, enrollment, session, true, token);
            return true;
        }
        catch (HttpRequestException ex) when (IsUnexplainedRefusal(ex))
        {
            ClearSession();
            if (await IsAccountClosedAsync(token).ConfigureAwait(false)) throw new DeviceRemovedException("This account was closed.");
            throw;
        }
        catch (DeviceRemovedException)
        {
            ClearSession();
            throw;
        }
        finally { ClearAccountSecrets(account); }
    }, ct);

    private static bool IsUnexplainedRefusal(HttpRequestException ex) =>
        ex is not (DeviceRemovedException or PasswordRefusedException) && ex.StatusCode == System.Net.HttpStatusCode.Unauthorized;

    private bool HasWitnessedClosureLocally()
    {
        var checkpoint = vault.ReadDirectoryCheckpoint();
        if (!checkpoint.Unavailable) return false;
        var log = vault.LoadControlLog();
        if (log.Count == 0) return false;
        var chain = ControlChainState.ReplayLog(log);
        return chain.IsRetired && chain.AccountId.AsSpan().SequenceEqual(checkpoint.AccountId) &&
            chain.HeadDigest.AsSpan().SequenceEqual(checkpoint.HeadDigest);
    }

    // A refusal alone does not establish that the account was closed.
    private async Task<bool> IsAccountClosedAsync(CancellationToken ct) =>
        (await TryReadDirectoryAfterRefusalAsync(ct).ConfigureAwait(false))?.Chain.IsRetired == true;

    private async Task<WitnessedDirectory?> TryReadDirectoryAfterRefusalAsync(CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(3));
        try { return await RefreshDirectoryCoreAsync(budget.Token).ConfigureAwait(false); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is (HttpRequestException or IOException or
            InvalidDataException or InvalidOperationException or CryptographicException or OperationCanceledException))
        {
            return null;
        }
    }

    public Task<bool> ExpireSessionAsync(CancellationToken ct = default) => RunAsync(token =>
    {
        token.ThrowIfCancellationRequested();
        long expiry = SessionExpiresAtUnixSeconds;
        if (expiry == 0 || expiry > DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return Task.FromResult(false);
        ClearSession();
        return Task.FromResult(true);
    }, ct);

    public Task<bool> SignOutAsync(CancellationToken ct = default) => RunAsync(async token =>
    {
        try
        {
            vault.SetStaySignedIn(false);
            return await wire.SignOutAsync(token).ConfigureAwait(false);
        }
        finally { ClearSession(); }
    }, ct);

    private static void RequireActive(StoredAccountState account)
    {
        if (account.IsRetired) throw new DeviceRemovedException();
        if (account.IsFrozenEquivocation) throw new CryptographicException("Account authority is unavailable.");
    }

    private static ECDsa OpenDeviceKey(StoredAccountState account)
    {
        var device = ECDsa.Create();
        try
        {
            device.ImportPkcs8PrivateKey(account.ServiceP256PrivateKey, out int read);
            if (read != account.ServiceP256PrivateKey.Length ||
                !device.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(account.ServiceP256PublicKey))
                throw new CryptographicException("Local device key mismatch.");
            return device;
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    private void Activate(StoredAccountState account, StoredEnrollment enrollment, AccountSession session,
        bool staySignedIn, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!enrollment.IsConfirmed && !vault.ConfirmEnrollment(account.AccountId, account.ControlChainHeadDigest))
            throw new InvalidDataException("Local enrollment changed during authentication.");
        vault.SetStaySignedIn(staySignedIn);
        wire.SetDeviceProofKey(account.ServiceP256PrivateKey);
        wire.SetSessionToken(session.Token);
        Interlocked.Exchange(ref sessionExpiry, session.ExpiresAtUnixSeconds);
    }

    private void ClearSession()
    {
        Interlocked.Exchange(ref sessionExpiry, 0);
        wire.SetSessionToken(null);
        wire.SetDeviceProofKey([]);
    }

    private static void ClearAccountSecrets(StoredAccountState account)
    {
        CryptographicOperations.ZeroMemory(account.ServiceP256PrivateKey);
        CryptographicOperations.ZeroMemory(account.MlsSigningPrivateSeed);
        CryptographicOperations.ZeroMemory(account.ArchiveWriterPrivateSeed);
        if (account.WrappedAdminPrivateSeed is not null)
            CryptographicOperations.ZeroMemory(account.WrappedAdminPrivateSeed);
    }

    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref closed) != 0, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime);
        await gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            // Serialized lifecycle work includes vault reads, signing and MLS updates. Run
            // it off the caller's UI thread so a send or sync cannot stall rendering.
            return await Task.Run(() => action(linked.Token), linked.Token).ConfigureAwait(false);
        }
        catch (SessionExpiredException)
        {
            // The service says the sign-in is gone; drop it now instead of
            // failing every operation until the local expiry time.
            ClearSession();
            throw;
        }
        finally { gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        await closing.CancelAsync().ConfigureAwait(false);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            ClearSession();
            try { wire.Dispose(); }
            finally
            {
                try { witness?.Dispose(); }
                finally { vault.Dispose(); }
            }
        }
        finally
        {
            gate.Release();
            closing.Dispose();
        }
    }
}
