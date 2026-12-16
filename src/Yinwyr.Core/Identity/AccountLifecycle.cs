using System.Net;
using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Identity;

public interface IAccountPasskeys
{
    Task<PasskeyCreation> CreateAsync(string rpId, byte[] accountId, string handle, byte[] challenge, CancellationToken ct);
    Task<PasskeyAssertion> AssertAsync(string rpId, byte[] credentialId, byte[] challenge, CancellationToken ct);
}

// Owns one unlocked installation and its in-memory service session. The host must
// drain its workspace writers and network consumers before disposing this owner.
public sealed partial class AccountLifecycle : IAsyncDisposable
{
    private readonly EncryptedVault vault;
    private readonly YinwyrWireClient wire;
    private readonly IAccountPasskeys passkeys;
    private readonly HttpFreshnessWitness? witness;
    private readonly string serviceOrigin;
    private readonly string rpId;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource closing = new();
    private readonly CancellationToken lifetime;
    private int closed;
    private long sessionExpiry;

    public AccountLifecycle(EncryptedVault vault, YinwyrWireClient wire, IAccountPasskeys passkeys, string serviceOrigin,
        HttpFreshnessWitness? witness = null)
    {
        if (!Uri.TryCreate(serviceOrigin, UriKind.Absolute, out var origin) ||
            origin.Scheme != Uri.UriSchemeHttps || origin.UserInfo.Length != 0 ||
            serviceOrigin != origin.GetLeftPart(UriPartial.Authority) ||
            Uri.CheckHostName(origin.IdnHost) != UriHostNameType.Dns ||
            wire.ServiceEndpoint.GetLeftPart(UriPartial.Authority) != serviceOrigin)
            throw new ArgumentException("A stable HTTPS service origin is required.", nameof(serviceOrigin));
        this.vault = vault;
        this.wire = wire;
        this.passkeys = passkeys;
        this.witness = witness;
        this.serviceOrigin = serviceOrigin;
        rpId = origin.IdnHost;
        lifetime = closing.Token;
    }

    public long SessionExpiresAtUnixSeconds => Interlocked.Read(ref sessionExpiry);

    public Task RegisterAsync(string rawHandle, string displayName, string deviceLabel,
        IVaultKeyProtector adminProtector, Func<string, CancellationToken, Task<bool>> confirmRecoverySaved,
        CancellationToken ct = default) => RunAsync(async token =>
    {
        if (vault.HasAccount() || vault.HasPendingDeviceLink())
            throw new InvalidOperationException("This installation already has an identity.");
        var qualification = adminProtector.ProbeQualification();
        if (!qualification.CanProtectKeys)
            throw new CryptographicException("Protected administrator key custody is unavailable.");

        string handle = HandleRules.NormalizeAndValidate(rawHandle);
        string label = HandleRules.SanitizeDisplayText(deviceLabel, 64);
        if (label.Length == 0) throw new ArgumentException("A device label is required.", nameof(deviceLabel));
        string name = HandleRules.SanitizeDisplayText(displayName, 64);
        if (name.Length == 0) name = handle;
        byte[] accountId = RandomNumberGenerator.GetBytes(32);
        byte[] deviceId = RandomNumberGenerator.GetBytes(16);
        byte[] capability = RandomNumberGenerator.GetBytes(32);
        byte[] recovery = [], admin = [], mls = [], archive = [], servicePrivate = [];
        try
        {
            byte[] recoveryPublic, adminPublic, mlsPublic, archivePublic;
            (recovery, recoveryPublic) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            (admin, adminPublic) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            (mls, mlsPublic) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            (archive, archivePublic) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            using var service = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            servicePrivate = service.ExportPkcs8PrivateKey();
            byte[] servicePublic = service.ExportSubjectPublicKeyInfo();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var device = new DeviceIdentityRecord(deviceId, label, servicePublic, mlsPublic, archivePublic, now);
            byte[] genesis = ControlRecordCodec.SignGenesis(recovery, recoveryPublic, accountId, adminPublic, handle, device, now);
            var chain = ControlChainState.FromGenesis(genesis);
            if (!await confirmRecoverySaved(RecoveryKeyCodec.Encode(accountId, serviceOrigin, recoveryPublic, recovery), token)
                    .ConfigureAwait(false))
                throw new OperationCanceledException("Recovery record was not confirmed.");
            CryptographicOperations.ZeroMemory(recovery);
            token.ThrowIfCancellationRequested();

            byte[] adminContext = [.. "yinwyr-admin-v1"u8, .. accountId, .. deviceId];
            byte[] wrappedAdmin = await adminProtector.WrapAsync(admin, adminContext, token).ConfigureAwait(false);
            CryptographicOperations.ZeroMemory(admin);
            token.ThrowIfCancellationRequested();
            byte[] capabilityHash = SHA256.HashData(capability);
            var challenge = await wire.BeginEnrollmentAsync(accountId, genesis, capabilityHash, token).ConfigureAwait(false);
            var credential = await passkeys.CreateAsync(rpId, accountId, handle, challenge.Nonce, token).ConfigureAwait(false);
            // Once the credential ceremony returns, persist its pending proof before observing cancellation.
            var account = new StoredAccountState(accountId, handle, name, deviceId, true,
                servicePrivate, servicePublic, mls, mlsPublic, archive, archivePublic, wrappedAdmin,
                chain.HeadDigest, 1, 0, 0, 0, false, false);
            var enrollment = new StoredEnrollment(serviceOrigin, credential.CredentialId, capability, false, true);
            vault.SavePendingEnrollment(account, genesis, enrollment, new StoredEnrollmentCreation(challenge.Id, credential));
            token.ThrowIfCancellationRequested();
            var assertion = await passkeys.AssertAsync(rpId, credential.CredentialId,
                EnrollmentBinding.AssertionChallenge(challenge, EnrollmentBinding.Compute(genesis, capabilityHash), credential.CredentialId),
                token).ConfigureAwait(false);
            var session = await wire.CompleteEnrollmentAsync(challenge, genesis, capabilityHash, credential, assertion, service, token)
                .ConfigureAwait(false);
            Activate(account, enrollment, session, true, token);
        }
        finally
        {
            foreach (byte[] secret in new[] { recovery, admin, mls, archive, servicePrivate, capability })
                CryptographicOperations.ZeroMemory(secret);
        }
        return true;
    }, ct);

    // Automatic reconnection respects explicit sign-out. An expired service session
    // requires a fresh passkey assertion and device proof, not a persistent bearer.
    public Task<bool> ConnectAsync(bool explicitSignIn, bool staySignedIn = true, bool forceReauthentication = false,
        CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            var enrollment = vault.LoadEnrollment() ?? throw new InvalidOperationException("No local account enrollment.");
            try
            {
                if (enrollment.ServiceOrigin != serviceOrigin)
                    throw new CryptographicException("Account belongs to a different service origin.");
                if (!explicitSignIn && !enrollment.StaySignedIn) return false;
                var account = vault.LoadAccountState() ?? throw new InvalidDataException("Missing local identity.");
                try
                {
                    if (account.IsRetired || account.IsFrozenEquivocation)
                    {
                        ClearSession();
                        throw new CryptographicException("Account authority is unavailable.");
                    }
                    if (!forceReauthentication && SessionExpiresAtUnixSeconds > DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                    {
                        if (explicitSignIn && enrollment.StaySignedIn != staySignedIn)
                            vault.SetStaySignedIn(staySignedIn);
                        return true;
                    }
                    ClearSession();
                    using var device = ECDsa.Create();
                    device.ImportPkcs8PrivateKey(account.ServiceP256PrivateKey, out int read);
                    if (read != account.ServiceP256PrivateKey.Length ||
                        !device.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(account.ServiceP256PublicKey))
                        throw new CryptographicException("Local device key mismatch.");
                    AccountSession session;
                    var pendingRecovery=!enrollment.IsConfirmed?vault.LoadPendingRecoveryRetry():null;
                    var challenge = await wire.BeginSignInAsync(account.AccountId, token).ConfigureAwait(false);
                    var assertion = await passkeys.AssertAsync(rpId, enrollment.CredentialId, challenge.Nonce, token).ConfigureAwait(false);
                    try
                    {
                        session = await wire.CompleteSignInAsync(challenge, account.AccountId, account.OwnDeviceId,
                            enrollment.CredentialId, assertion, device, token).ConfigureAwait(false);
                    }
                    catch (HttpRequestException ex) when (!enrollment.IsConfirmed && explicitSignIn && ex.StatusCode == HttpStatusCode.Unauthorized)
                    {
                        // The server may not have committed. Preserve the identity and credential even if
                        // the service lies about its state or the fresh retry also fails.
                        if (pendingRecovery is not null)
                        {
                            session=await RetryRecoveryAsync(account,enrollment,pendingRecovery,device,token).ConfigureAwait(false);
                        }
                        else
                        {
                        var linkedRetry=vault.LoadPendingLinkedCredential();
                        if (linkedRetry is not null)
                        {
                            var current=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
                            if (!current.OwnDeviceActive) throw new CryptographicException("Device admission revoked.");
                            var freshLink=await wire.BeginLinkEnrollmentAsync(account.AccountId,account.OwnDeviceId,
                                linkedRetry.AdmissionDigest,token).ConfigureAwait(false);
                            var linkBinding=LinkEnrollmentBinding.Compute(account.AccountId,account.OwnDeviceId,linkedRetry.AdmissionDigest);
                            var linkProof=await passkeys.AssertAsync(rpId,enrollment.CredentialId,
                                LinkEnrollmentBinding.AssertionChallenge(freshLink,linkBinding,enrollment.CredentialId),token).ConfigureAwait(false);
                            current=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
                            if (!current.OwnDeviceActive) throw new CryptographicException("Device admission revoked.");
                            session=await wire.CompleteLinkEnrollmentAsync(freshLink,account.AccountId,account.OwnDeviceId,
                                linkedRetry.AdmissionDigest,linkedRetry.Creation.Credential,linkProof,device,
                                linkedRetry.Creation.ChallengeId,token).ConfigureAwait(false);
                            var updated=vault.LoadAccountState() ?? throw new InvalidDataException("Account missing.");
                            try { Activate(updated,enrollment,session,staySignedIn,token); }
                            finally { ClearAccountSecrets(updated); }
                            return true;
                        }
                        var retry = vault.LoadPendingEnrollmentRetry();
                        if (retry is null) throw;
                        byte[] hash = SHA256.HashData(enrollment.InboxWriteCapability);
                        var fresh = await wire.BeginEnrollmentAsync(account.AccountId, retry.Genesis, hash, token).ConfigureAwait(false);
                        var proof = await passkeys.AssertAsync(rpId, enrollment.CredentialId,
                            EnrollmentBinding.AssertionChallenge(fresh, EnrollmentBinding.Compute(retry.Genesis, hash), enrollment.CredentialId),
                            token).ConfigureAwait(false);
                        session = await wire.ResumeEnrollmentAsync(fresh, retry.Creation.ChallengeId, retry.Genesis, hash,
                            retry.Creation.Credential, proof, device, token).ConfigureAwait(false);
                        }
                    }
                    if (pendingRecovery is not null)
                    {
                        var recovered=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
                        if (!recovered.OwnDeviceActive) throw new CryptographicException("Recovered device authority unavailable.");
                        var updated=vault.LoadAccountState()??throw new InvalidDataException("Recovered account missing.");
                        try { Activate(updated,enrollment,session,explicitSignIn?staySignedIn:enrollment.StaySignedIn,token); }
                        finally { ClearAccountSecrets(updated); }
                        return true;
                    }
                    Activate(account, enrollment, session, explicitSignIn ? staySignedIn : enrollment.StaySignedIn, token);
                    return true;
                }
                finally { ClearAccountSecrets(account); }
            }
            finally { CryptographicOperations.ZeroMemory(enrollment.InboxWriteCapability); }
        }, ct);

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
    }

    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref closed) != 0, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime);
        await gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            return await action(linked.Token).ConfigureAwait(false);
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
