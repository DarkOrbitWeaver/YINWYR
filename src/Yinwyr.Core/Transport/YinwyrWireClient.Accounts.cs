using System.Net.Http.Headers;
using System.Security.Cryptography;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Identity;

namespace Yinwyr.Core.Transport;

public sealed record AccountChallenge(string Id, byte[] Nonce, long ExpiresAtUnixSeconds);
public sealed record PasskeyCreation(byte[] CredentialId, byte[] PublicKey, byte[] AttestationObject, byte[] ClientData);
public sealed record PasskeyAssertion(byte[] CredentialId, byte[] AuthenticatorData, byte[] ClientData, byte[] Signature);

public sealed class AccountSession(string token, long expiresAtUnixSeconds)
{
    public string Token { get; } = token;
    public long ExpiresAtUnixSeconds { get; } = expiresAtUnixSeconds;
}

public static class EnrollmentBinding
{
    public static byte[] Compute(ReadOnlySpan<byte> signedGenesis, ReadOnlySpan<byte> writeCapabilityHash, bool recovery = false)
    {
        if (writeCapabilityHash.Length != 32 || signedGenesis.Length is < 64 or > YinwyrWireClient.MaxControlBytes)
            throw new ArgumentException("Invalid enrollment identity or capability.");
        using var w = new CborCanonicalWriter();
        w.WriteArrayHeader(recovery ? 3 : 2);
        if (recovery) w.WriteText("yinwyr-recovery-v1");
        w.WriteBytes(signedGenesis);
        w.WriteBytes(writeCapabilityHash);
        return SHA384.HashData(w.ToArray());
    }

    public static byte[] AssertionChallenge(AccountChallenge challenge, byte[] binding, byte[] credentialId, bool recovery = false)
    {
        using var w = new CborCanonicalWriter();
        w.WriteArrayHeader(4);
        w.WriteText(recovery ? "yinwyr-recovery-assertion-v1" : "yinwyr-enroll-assertion-v1");
        w.WriteBytes(challenge.Nonce);
        w.WriteBytes(binding);
        w.WriteBytes(credentialId);
        return SHA256.HashData(w.ToArray());
    }

    public static byte[] DeviceProof(AccountChallenge challenge, byte[] binding, PasskeyCreation credential, ECDsa deviceKey, bool recovery = false)
    {
        using var w = new CborCanonicalWriter();
        w.WriteArrayHeader(5);
        w.WriteText(recovery ? "yinwyr-recovery-device-v1" : "yinwyr-enroll-device-v1");
        w.WriteBytes(challenge.Nonce);
        w.WriteBytes(binding);
        w.WriteBytes(credential.CredentialId);
        w.WriteBytes(credential.PublicKey);
        return deviceKey.SignData(w.ToArray(), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }
}

public sealed partial class YinwyrWireClient
{
    public Task<AccountChallenge> BeginEnrollmentAsync(byte[] accountId, byte[] genesis, byte[] capabilityHash, CancellationToken ct = default)
    {
        var chain = ControlChainState.FromGenesis(genesis);
        if (!chain.AccountId.AsSpan().SequenceEqual(accountId))
            throw new InvalidDataException("Genesis belongs to a different account.");
        return BeginAccountChallengeAsync("register", accountId, EnrollmentBinding.Compute(genesis, capabilityHash), ct);
    }

    public Task<AccountChallenge> BeginRecoveryAsync(byte[] accountId, byte[] reset, byte[] capabilityHash, CancellationToken ct = default)
    {
        if (!CoseControl.TryExtractUnverifiedPayload(reset, out _, out _, out var raw, out _) ||
            !ControlRecordCodec.TryDecodePayload(raw, out var payload) ||
            payload.Operation != ControlRecordType.RecoveryReset ||
            !payload.AccountId.AsSpan().SequenceEqual(accountId))
            throw new InvalidDataException("Invalid recovery reset.");
        return BeginAccountChallengeAsync("recover", accountId, EnrollmentBinding.Compute(reset, capabilityHash, recovery:true), ct);
    }

    public Task<AccountSession> CompleteRecoveryAsync(AccountChallenge challenge, byte[] reset, byte[] capabilityHash,
        PasskeyCreation credential, PasskeyAssertion assertion, ECDsa deviceKey, string? originalChallengeId = null,
        CancellationToken ct = default)
    {
        if (originalChallengeId is not null && (!Guid.TryParseExact(originalChallengeId, "D", out _) || originalChallengeId == challenge.Id))
            throw new ArgumentException("Invalid original recovery challenge.");
        return CompleteEnrollmentCoreAsync(challenge, reset, capabilityHash, credential, assertion, deviceKey,
            originalChallengeId, ct, recovery:true);
    }

    public Task<AccountChallenge> BeginSignInAsync(byte[] accountId, CancellationToken ct = default) =>
        BeginAccountChallengeAsync("login", accountId, null, ct);

    private async Task<AccountChallenge> BeginAccountChallengeAsync(string ceremony, byte[] accountId, byte[]? binding, CancellationToken ct)
    {
        if (accountId.Length != 32) throw new ArgumentException("Account ID must be 32 bytes.", nameof(accountId));
        using var w = new CborCanonicalWriter();
        w.WriteMapHeader(binding is null ? 2 : 3);
        w.WriteInt(1); w.WriteText(ceremony);
        w.WriteInt(2); w.WriteBytes(accountId);
        if (binding is not null) { w.WriteInt(3); w.WriteBytes(binding); }
        byte[] body = await SendAccountRequestAsync("/v1/auth/start", w.ToArray(), ct).ConfigureAwait(false);
        var r = new CborCanonicalReader(body);
        if (r.ReadMapHeader(3) != 3 || r.ReadInt32() != 1) throw InvalidAccountResponse();
        string id = r.ReadText(36);
        if (!Guid.TryParseExact(id, "D", out _) || r.ReadInt32() != 2) throw InvalidAccountResponse();
        byte[] nonce = r.ReadBytes(32).ToArray();
        if (nonce.Length != 32 || r.ReadInt32() != 3) throw InvalidAccountResponse();
        long expires = r.ReadInt64();
        r.EnsureConsumed();
        ValidateExpiry(expires, 120);
        return new AccountChallenge(id, nonce, expires);
    }

    public Task<AccountSession> CompleteEnrollmentAsync(AccountChallenge challenge, byte[] genesis, byte[] capabilityHash,
        PasskeyCreation credential, PasskeyAssertion assertion, ECDsa deviceKey, CancellationToken ct = default) =>
        CompleteEnrollmentCoreAsync(challenge, genesis, capabilityHash, credential, assertion, deviceKey, null, ct);

    public Task<AccountSession> ResumeEnrollmentAsync(AccountChallenge challenge, string originalChallengeId,
        byte[] genesis, byte[] capabilityHash, PasskeyCreation credential, PasskeyAssertion assertion,
        ECDsa deviceKey, CancellationToken ct = default)
    {
        if (!Guid.TryParseExact(originalChallengeId, "D", out _) || originalChallengeId == challenge.Id)
            throw new ArgumentException("Invalid original enrollment challenge.", nameof(originalChallengeId));
        return CompleteEnrollmentCoreAsync(challenge, genesis, capabilityHash, credential, assertion, deviceKey, originalChallengeId, ct);
    }

    private async Task<AccountSession> CompleteEnrollmentCoreAsync(AccountChallenge challenge, byte[] genesis, byte[] capabilityHash,
        PasskeyCreation credential, PasskeyAssertion assertion, ECDsa deviceKey, string? originalChallengeId, CancellationToken ct, bool recovery = false)
    {
        ValidateChallenge(challenge);
        ValidateAssertion(assertion, credential.CredentialId);
        if (credential.PublicKey.Length != 65 || credential.PublicKey[0] != 4 ||
            credential.AttestationObject.Length is < 1 or > 8192 || credential.ClientData.Length is < 1 or > 4096)
            throw new InvalidDataException("Invalid platform registration result.");
        byte[] binding = EnrollmentBinding.Compute(genesis, capabilityHash, recovery);
        byte[] deviceProof = EnrollmentBinding.DeviceProof(challenge, binding, credential, deviceKey, recovery);
        using var w = new CborCanonicalWriter();
        w.WriteMapHeader(originalChallengeId is null ? 9 : 10);
        w.WriteInt(1); w.WriteText(challenge.Id);
        w.WriteInt(2); w.WriteBytes(genesis);
        w.WriteInt(3); w.WriteBytes(capabilityHash);
        w.WriteInt(4); w.WriteBytes(credential.AttestationObject);
        w.WriteInt(5); w.WriteBytes(credential.ClientData);
        w.WriteInt(6); w.WriteBytes(assertion.AuthenticatorData);
        w.WriteInt(7); w.WriteBytes(assertion.ClientData);
        w.WriteInt(8); w.WriteBytes(assertion.Signature);
        w.WriteInt(9); w.WriteBytes(deviceProof);
        if (originalChallengeId is not null) { w.WriteInt(10); w.WriteText(originalChallengeId); }
        byte[] body = await SendAccountRequestAsync(recovery ? "/v1/recovery/reset" : "/v1/accounts", w.ToArray(), ct).ConfigureAwait(false);
        var r = new CborCanonicalReader(body);
        if (r.ReadMapHeader(3) != 3 || r.ReadInt32() != 1 ||
            !CryptographicOperations.FixedTimeEquals(r.ReadBytes(48), SHA384.HashData(genesis)) || r.ReadInt32() != 2)
            throw InvalidAccountResponse();
        string token = r.ReadText(64);
        if (r.ReadInt32() != 3) throw InvalidAccountResponse();
        long expires = r.ReadInt64();
        r.EnsureConsumed();
        return ValidateSession(token, expires);
    }

    public async Task<AccountSession> CompleteSignInAsync(AccountChallenge challenge, byte[] accountId, byte[] deviceId,
        byte[] expectedCredentialId, PasskeyAssertion assertion, ECDsa deviceKey, CancellationToken ct = default)
    {
        ValidateChallenge(challenge);
        ValidateAssertion(assertion, expectedCredentialId);
        if (accountId.Length != 32 || deviceId.Length != 16) throw new ArgumentException("Invalid local account or device.");
        byte[] pop = deviceKey.SignData(challenge.Nonce, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        using var w = new CborCanonicalWriter();
        w.WriteMapHeader(8);
        w.WriteInt(1); w.WriteText(challenge.Id);
        w.WriteInt(2); w.WriteBytes(assertion.CredentialId);
        w.WriteInt(4); w.WriteBytes(assertion.AuthenticatorData);
        w.WriteInt(5); w.WriteBytes(assertion.ClientData);
        w.WriteInt(6); w.WriteBytes(assertion.Signature);
        w.WriteInt(7); w.WriteBytes(accountId);
        w.WriteInt(8); w.WriteBytes(deviceId);
        w.WriteInt(9); w.WriteBytes(pop);
        byte[] body = await SendAccountRequestAsync("/v1/auth/finish", w.ToArray(), ct).ConfigureAwait(false);
        var r = new CborCanonicalReader(body);
        if (r.ReadMapHeader(3) != 3 || r.ReadInt32() != 1) throw InvalidAccountResponse();
        string token = r.ReadText(64);
        if (r.ReadInt32() != 2 || r.ReadText(32) != "linked" || r.ReadInt32() != 3) throw InvalidAccountResponse();
        long expires = r.ReadInt64();
        r.EnsureConsumed();
        return ValidateSession(token, expires);
    }

    public async Task<bool> SignOutAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        try
        {
            if (string.IsNullOrEmpty(activeSessionToken)) return false;
            if (deviceProofKey is null) throw new InvalidOperationException("Device proof key not configured.");
            using var req = BuildCborPost("/v1/auth/logout", [0xa0], includeSession: true);
            using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized) return false;
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentType?.MediaType != "application/cbor") throw InvalidAccountResponse();
            byte[] body = await ReadBoundedBytesAsync(response.Content, 32, ct).ConfigureAwait(false);
            var r = new CborCanonicalReader(body);
            if (r.ReadMapHeader(1) != 1 || r.ReadInt32() != 1 || !r.ReadBool()) throw InvalidAccountResponse();
            r.EnsureConsumed();
            return true;
        }
        finally
        {
            activeSessionToken = null;
            deviceProofKey?.Dispose();
            deviceProofKey = null;
        }
    }

    private async Task<byte[]> SendAccountRequestAsync(string path, byte[] body, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var req = BuildCborPost(path, body, includeSession: false);
        using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "application/cbor")
            throw InvalidAccountResponse();
        return await ReadBoundedBytesAsync(response.Content, 2048, ct).ConfigureAwait(false);
    }

    private static void ValidateChallenge(AccountChallenge challenge)
    {
        if (!Guid.TryParseExact(challenge.Id, "D", out _) || challenge.Nonce.Length != 32) throw InvalidAccountResponse();
        ValidateExpiry(challenge.ExpiresAtUnixSeconds, 120);
    }

    private static void ValidateExpiry(long expiry, long lifetime)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (expiry <= now || expiry > now + lifetime + 60) throw InvalidAccountResponse();
    }

    private static AccountSession ValidateSession(string token, long expiry)
    {
        if (token.Length != 64 || token.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw InvalidAccountResponse();
        ValidateExpiry(expiry, 900);
        return new AccountSession(token, expiry);
    }

    private static void ValidateAssertion(PasskeyAssertion assertion, byte[] expectedCredential)
    {
        if (expectedCredential.Length is < 1 or > 1023 || !assertion.CredentialId.AsSpan().SequenceEqual(expectedCredential) ||
            assertion.AuthenticatorData.Length != 37 || assertion.ClientData.Length is < 1 or > 4096 ||
            assertion.Signature.Length is < 8 or > 80)
            throw new InvalidDataException("Invalid platform assertion or credential mismatch.");
    }

    private static InvalidDataException InvalidAccountResponse() => new("Invalid account service response.");
}
