using System.Security.Cryptography;
using System.Text.Json;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Identity;

namespace Yinwyr.Core.Transport;

public sealed record AccountChallenge(string Id, byte[] Nonce, long ExpiresAtUnixSeconds);
public sealed record LinkEnrollmentSession(AccountSession Session, byte[] PasswordSalt, int PasswordIterations);

public sealed class AccountSession(string token, long expiresAtUnixSeconds)
{
    public string Token { get; } = token;
    public long ExpiresAtUnixSeconds { get; } = expiresAtUnixSeconds;
}

public static class EnrollmentBinding
{
    // Bind the password credential to the enrollment or recovery challenge.
    public static byte[] ComputeV2(ReadOnlySpan<byte> signedGenesis, ReadOnlySpan<byte> writeCapabilityHash,
        ReadOnlySpan<byte> passwordSalt, int passwordIterations, ReadOnlySpan<byte> passwordKey, bool recovery = false)
    {
        if (writeCapabilityHash.Length != 32 || signedGenesis.Length is < 64 or > YinwyrWireClient.MaxControlBytes)
            throw new ArgumentException("Invalid enrollment identity or capability.");
        using var w = new CborCanonicalWriter();
        w.WriteArrayHeader(6);
        w.WriteText(recovery ? "yinwyr-recovery-v2" : "yinwyr-enrollment-v2");
        w.WriteBytes(signedGenesis);
        w.WriteBytes(writeCapabilityHash);
        w.WriteBytes(passwordSalt);
        w.WriteInt(passwordIterations);
        w.WriteBytes(passwordKey);
        return SHA384.HashData(w.ToArray());
    }

    public static byte[] DeviceProof(AccountChallenge challenge, byte[] binding, ECDsa deviceKey, bool recovery = false)
    {
        using var w = new CborCanonicalWriter();
        w.WriteArrayHeader(3);
        w.WriteText(recovery ? "yinwyr-recovery-device-v1" : "yinwyr-enroll-device-v1");
        w.WriteBytes(challenge.Nonce);
        w.WriteBytes(binding);
        return deviceKey.SignData(w.ToArray(), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }
}

public static class PasswordResetBinding
{
    public static byte[] Compute(byte[] accountId, byte[] deviceId, byte[] passwordSalt, int passwordIterations, byte[] passwordKey)
    {
        if (accountId.Length != 32 || deviceId.Length != 16 ||
            passwordSalt.Length != AccountPassword.SaltLength || passwordIterations != AccountPassword.KdfIterations ||
            passwordKey.Length != AccountPassword.KeyLength)
            throw new ArgumentException("Invalid password reset binding.");
        using var w = new CborCanonicalWriter();
        w.WriteArrayHeader(6);
        w.WriteText("yinwyr-password-reset-v1");
        w.WriteBytes(accountId);
        w.WriteBytes(deviceId);
        w.WriteBytes(passwordSalt);
        w.WriteInt(passwordIterations);
        w.WriteBytes(passwordKey);
        return SHA384.HashData(w.ToArray());
    }

    public static byte[] RecoveryProofMessage(AccountChallenge challenge, byte[] binding)
    {
        using var w = new CborCanonicalWriter();
        w.WriteArrayHeader(3);
        w.WriteText("yinwyr-password-reset-proof-v1");
        w.WriteBytes(challenge.Nonce);
        w.WriteBytes(binding);
        return w.ToArray();
    }

    public static byte[] DeviceProofMessage(AccountChallenge challenge, byte[] binding)
    {
        using var w = new CborCanonicalWriter();
        w.WriteArrayHeader(3);
        w.WriteText("yinwyr-password-reset-device-v1");
        w.WriteBytes(challenge.Nonce);
        w.WriteBytes(binding);
        return w.ToArray();
    }
}

public static class AlphaPasswordResetBinding
{
    public static byte[] Compute(byte[] accountId, byte[] deviceId, byte[] passwordSalt, int passwordIterations, byte[] passwordKey)
    {
        if (accountId.Length != 32 || deviceId.Length != 16 ||
            passwordSalt.Length != AccountPassword.SaltLength || passwordIterations != AccountPassword.KdfIterations ||
            passwordKey.Length != AccountPassword.KeyLength)
            throw new ArgumentException("Invalid password reset binding.");
        using var w = new CborCanonicalWriter();
        w.WriteArrayHeader(6);
        w.WriteText("yinwyr-alpha-password-reset-v1");
        w.WriteBytes(accountId);
        w.WriteBytes(deviceId);
        w.WriteBytes(passwordSalt);
        w.WriteInt(passwordIterations);
        w.WriteBytes(passwordKey);
        return SHA384.HashData(w.ToArray());
    }

    public static byte[] AdminProofMessage(AccountChallenge challenge, byte[] binding)
    {
        using var w = new CborCanonicalWriter();
        w.WriteArrayHeader(3);
        w.WriteText("yinwyr-alpha-password-reset-admin-v1");
        w.WriteBytes(challenge.Nonce);
        w.WriteBytes(binding);
        return w.ToArray();
    }

    public static byte[] DeviceProofMessage(AccountChallenge challenge, byte[] binding)
    {
        using var w = new CborCanonicalWriter();
        w.WriteArrayHeader(3);
        w.WriteText("yinwyr-alpha-password-reset-device-v1");
        w.WriteBytes(challenge.Nonce);
        w.WriteBytes(binding);
        return w.ToArray();
    }
}

public sealed partial class YinwyrWireClient
{
    public Task<AccountChallenge> BeginEnrollmentAsync(byte[] accountId, byte[] genesis, byte[] capabilityHash,
        byte[] passwordKey, byte[] passwordSalt, int passwordIterations, CancellationToken ct = default)
    {
        var chain = ControlChainState.FromGenesis(genesis);
        if (!chain.AccountId.AsSpan().SequenceEqual(accountId))
            throw new InvalidDataException("Genesis belongs to a different account.");
        ValidatePasswordCredential(passwordKey, passwordSalt, passwordIterations);
        return BeginAccountChallengeAsync("register", accountId,
            EnrollmentBinding.ComputeV2(genesis, capabilityHash, passwordSalt, passwordIterations, passwordKey), ct);
    }

    public Task<AccountChallenge> BeginRecoveryAsync(byte[] accountId, byte[] reset, byte[] capabilityHash,
        byte[] passwordKey, byte[] passwordSalt, int passwordIterations, CancellationToken ct = default)
    {
        if (!CoseControl.TryExtractUnverifiedPayload(reset, out _, out _, out var raw, out _) ||
            !ControlRecordCodec.TryDecodePayload(raw, out var payload) ||
            payload.Operation != ControlRecordType.RecoveryReset ||
            !payload.AccountId.AsSpan().SequenceEqual(accountId))
            throw new InvalidDataException("Invalid recovery reset.");
        ValidatePasswordCredential(passwordKey, passwordSalt, passwordIterations);
        return BeginAccountChallengeAsync("recover", accountId,
            EnrollmentBinding.ComputeV2(reset, capabilityHash, passwordSalt, passwordIterations, passwordKey, recovery: true), ct);
    }

    public Task<AccountSession> CompleteRecoveryAsync(AccountChallenge challenge, byte[] reset, byte[] capabilityHash,
        byte[] passwordKey, byte[] passwordSalt, int passwordIterations, ECDsa deviceKey, CancellationToken ct = default) =>
        CompleteEnrollmentCoreAsync(challenge, reset, capabilityHash, passwordKey, passwordSalt, passwordIterations,
            deviceKey, ct, recovery: true);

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
        byte[] body = await SendAccountRequestAsync("/v1/auth/start", w.ToArray(), ct, renewal: ceremony == "device").ConfigureAwait(false);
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
        byte[] passwordKey, byte[] passwordSalt, int passwordIterations, ECDsa deviceKey, CancellationToken ct = default) =>
        CompleteEnrollmentCoreAsync(challenge, genesis, capabilityHash, passwordKey, passwordSalt, passwordIterations,
            deviceKey, ct, recovery: false);

    private async Task<AccountSession> CompleteEnrollmentCoreAsync(AccountChallenge challenge, byte[] genesis, byte[] capabilityHash,
        byte[] passwordKey, byte[] passwordSalt, int passwordIterations, ECDsa deviceKey, CancellationToken ct, bool recovery = false)
    {
        ValidateChallenge(challenge);
        ValidatePasswordCredential(passwordKey, passwordSalt, passwordIterations);
        byte[] binding = EnrollmentBinding.ComputeV2(genesis, capabilityHash, passwordSalt, passwordIterations, passwordKey, recovery);
        byte[] deviceProof = EnrollmentBinding.DeviceProof(challenge, binding, deviceKey, recovery);
        using var w = new CborCanonicalWriter();
        w.WriteMapHeader(7);
        w.WriteInt(1); w.WriteText(challenge.Id);
        w.WriteInt(2); w.WriteBytes(genesis);
        w.WriteInt(3); w.WriteBytes(capabilityHash);
        w.WriteInt(4); w.WriteBytes(passwordKey);
        w.WriteInt(5); w.WriteBytes(passwordSalt);
        w.WriteInt(6); w.WriteInt(passwordIterations);
        w.WriteInt(7); w.WriteBytes(deviceProof);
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
        byte[] passwordKey, ECDsa deviceKey, CancellationToken ct = default)
    {
        ValidateChallenge(challenge);
        if (accountId.Length != 32 || deviceId.Length != 16 || passwordKey.Length != AccountPassword.KeyLength)
            throw new ArgumentException("Invalid local account, device or password key.");
        using var transcript = new CborCanonicalWriter();
        transcript.WriteArrayHeader(5);
        transcript.WriteText("yinwyr-password-login-v1");
        transcript.WriteBytes(challenge.Nonce);
        transcript.WriteBytes(accountId);
        transcript.WriteBytes(deviceId);
        transcript.WriteText(challenge.Id);
        byte[] signature = deviceKey.SignData(transcript.ToArray(), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        using var w = new CborCanonicalWriter();
        w.WriteMapHeader(5);
        w.WriteInt(1); w.WriteText(challenge.Id);
        w.WriteInt(2); w.WriteBytes(accountId);
        w.WriteInt(3); w.WriteBytes(deviceId);
        w.WriteInt(4); w.WriteBytes(passwordKey);
        w.WriteInt(5); w.WriteBytes(signature);
        byte[] body = await SendAccountRequestAsync("/v1/auth/finish", w.ToArray(), ct).ConfigureAwait(false);
        return ParseSession(body);
    }

    public Task<AccountChallenge> BeginPasswordResetAsync(byte[] accountId, byte[] binding, CancellationToken ct = default) =>
        BeginAccountChallengeAsync("reset", accountId, binding, ct);

    public Task<AccountChallenge> BeginAlphaPasswordResetAsync(byte[] accountId, byte[] binding, CancellationToken ct = default) =>
        BeginAccountChallengeAsync("reset-alpha", accountId, binding, ct);

    public async Task<AccountSession> CompleteAlphaPasswordResetAsync(AccountChallenge challenge, byte[] accountId, byte[] deviceId,
        byte[] passwordKey, byte[] passwordSalt, int passwordIterations, byte[] adminSignature, byte[] deviceSignature,
        CancellationToken ct = default)
    {
        ValidateChallenge(challenge);
        ValidatePasswordCredential(passwordKey, passwordSalt, passwordIterations);
        if (accountId.Length != 32 || deviceId.Length != 16 ||
            adminSignature.Length != SignaturePrimitives.MlDsa44SignatureSize || deviceSignature.Length != 64)
            throw new ArgumentException("Invalid password reset proof.");
        using var w = new CborCanonicalWriter();
        w.WriteMapHeader(8);
        w.WriteInt(1); w.WriteText(challenge.Id);
        w.WriteInt(2); w.WriteBytes(accountId);
        w.WriteInt(3); w.WriteBytes(deviceId);
        w.WriteInt(4); w.WriteBytes(passwordKey);
        w.WriteInt(5); w.WriteBytes(passwordSalt);
        w.WriteInt(6); w.WriteInt(passwordIterations);
        w.WriteInt(7); w.WriteBytes(adminSignature);
        w.WriteInt(8); w.WriteBytes(deviceSignature);
        byte[] body = await SendAccountRequestAsync("/v1/auth/password/reset-alpha", w.ToArray(), ct).ConfigureAwait(false);
        return ParseSession(body);
    }

    public async Task<AccountSession> CompletePasswordResetAsync(AccountChallenge challenge, byte[] accountId, byte[] deviceId,
        byte[] passwordKey, byte[] passwordSalt, int passwordIterations, byte[] recoverySignature, byte[] deviceSignature,
        CancellationToken ct = default)
    {
        ValidateChallenge(challenge);
        ValidatePasswordCredential(passwordKey, passwordSalt, passwordIterations);
        if (accountId.Length != 32 || deviceId.Length != 16 ||
            recoverySignature.Length != SignaturePrimitives.MlDsa44SignatureSize || deviceSignature.Length != 64)
            throw new ArgumentException("Invalid password reset proof.");
        using var w = new CborCanonicalWriter();
        w.WriteMapHeader(8);
        w.WriteInt(1); w.WriteText(challenge.Id);
        w.WriteInt(2); w.WriteBytes(accountId);
        w.WriteInt(3); w.WriteBytes(deviceId);
        w.WriteInt(4); w.WriteBytes(passwordKey);
        w.WriteInt(5); w.WriteBytes(passwordSalt);
        w.WriteInt(6); w.WriteInt(passwordIterations);
        w.WriteInt(7); w.WriteBytes(recoverySignature);
        w.WriteInt(8); w.WriteBytes(deviceSignature);
        byte[] body = await SendAccountRequestAsync("/v1/auth/password/reset", w.ToArray(), ct).ConfigureAwait(false);
        return ParseSession(body);
    }
    public async Task<AccountSession> RenewSessionAsync(byte[] accountId, byte[] deviceId, ECDsa deviceKey, CancellationToken ct = default)
    {
        if (accountId.Length != 32 || deviceId.Length != 16)
            throw new ArgumentException("Invalid account or device identity.");
        var challenge = await BeginAccountChallengeAsync("device", accountId, null, ct).ConfigureAwait(false);
        using var transcript = new CborCanonicalWriter();
        transcript.WriteArrayHeader(5);
        transcript.WriteText("yinwyr-device-session-v1");
        transcript.WriteBytes(challenge.Nonce);
        transcript.WriteBytes(accountId);
        transcript.WriteBytes(deviceId);
        transcript.WriteText(challenge.Id);
        byte[] signature = deviceKey.SignData(transcript.ToArray(), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        using var w = new CborCanonicalWriter();
        w.WriteMapHeader(4);
        w.WriteInt(1); w.WriteText(challenge.Id);
        w.WriteInt(2); w.WriteBytes(accountId);
        w.WriteInt(3); w.WriteBytes(deviceId);
        w.WriteInt(4); w.WriteBytes(signature);
        byte[] body = await SendAccountRequestAsync("/v1/auth/device", w.ToArray(), ct, renewal: true).ConfigureAwait(false);
        return ParseSession(body);
    }

    public Task<AccountChallenge> BeginRevokeOwnDeviceChallengeAsync(byte[] accountId, CancellationToken ct = default)
    {
        if (accountId.Length != 32) throw new ArgumentException("Invalid account identity.", nameof(accountId));
        return BeginAccountChallengeAsync("revoke-self", accountId, null, ct);
    }

    public async Task<bool> CompleteRevokeOwnDeviceAsync(AccountChallenge challenge, byte[] accountId, byte[] deviceId,
        ECDsa deviceKey, CancellationToken ct = default)
    {
        ValidateChallenge(challenge);
        if (accountId.Length != 32 || deviceId.Length != 16 || deviceKey is null)
            throw new ArgumentException("Invalid self-revocation parameters.");
        using var transcript = new CborCanonicalWriter();
        transcript.WriteArrayHeader(5);
        transcript.WriteText("yinwyr-revoke-self-v1");
        transcript.WriteBytes(challenge.Nonce);
        transcript.WriteBytes(accountId);
        transcript.WriteBytes(deviceId);
        transcript.WriteText(challenge.Id);
        byte[] signature = deviceKey.SignData(transcript.ToArray(), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        using var w = new CborCanonicalWriter();
        w.WriteMapHeader(4);
        w.WriteInt(1); w.WriteText(challenge.Id);
        w.WriteInt(2); w.WriteBytes(accountId);
        w.WriteInt(3); w.WriteBytes(deviceId);
        w.WriteInt(4); w.WriteBytes(signature);
        try
        {
            byte[] body = await SendAccountRequestAsync("/v1/auth/revoke-self", w.ToArray(), ct).ConfigureAwait(false);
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
            ThrowIfServiceBusy(response);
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

    private async Task<byte[]> SendAccountRequestAsync(string path, byte[] body, CancellationToken ct, bool renewal = false)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var req = BuildCborPost(path, body, includeSession: renewal && deviceProofKey is not null);
        using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        ThrowIfServiceBusy(response);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            ThrowIfRefused(await ReadBoundedBytesAsync(response.Content, 2048, ct).ConfigureAwait(false));
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "application/cbor")
            throw InvalidAccountResponse();
        return await ReadBoundedBytesAsync(response.Content, 2048, ct).ConfigureAwait(false);
    }

    private static void ThrowIfRefused(byte[] body)
    {
        if (ReadServiceErrorCode(body) == "device_removed") throw new DeviceRemovedException();
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.TryGetProperty("passwordSalt", out var salt) && salt.GetString() is { } hex &&
                hex.Length == AccountPassword.SaltLength * 2)
                throw new PasswordRefusedException(Convert.FromHexString(hex));
        }
        // Without a readable answer it is an ordinary refusal.
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException) { }
    }

    private static AccountSession ParseSession(byte[] body)
    {
        var r = new CborCanonicalReader(body);
        if (r.ReadMapHeader(3) != 3 || r.ReadInt32() != 1) throw InvalidAccountResponse();
        string token = r.ReadText(64);
        if (r.ReadInt32() != 2 || r.ReadText(32) != "linked" || r.ReadInt32() != 3) throw InvalidAccountResponse();
        long expires = r.ReadInt64();
        r.EnsureConsumed();
        return ValidateSession(token, expires);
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

    private static void ValidatePasswordCredential(byte[] passwordKey, byte[] passwordSalt, int passwordIterations)
    {
        if (passwordKey.Length != AccountPassword.KeyLength ||
            passwordSalt.Length != AccountPassword.SaltLength ||
            passwordIterations != AccountPassword.KdfIterations)
            throw new ArgumentException("Invalid password credential.");
    }

    private static InvalidDataException InvalidAccountResponse() => new("Invalid account service response.");
}
