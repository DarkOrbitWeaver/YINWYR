using System.Security.Cryptography;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Transport;

public static class LinkEnrollmentBinding
{
    public static byte[] Compute(ReadOnlySpan<byte> accountId, ReadOnlySpan<byte> deviceId, ReadOnlySpan<byte> admissionDigest)
    {
        if (accountId.Length != 32 || deviceId.Length != 16 || admissionDigest.Length != 48)
            throw new ArgumentException("Invalid signed device admission binding.");
        using var w = new CborCanonicalWriter();
        w.WriteArrayHeader(4);
        w.WriteText("yinwyr-link-enrollment-v1");
        w.WriteBytes(accountId); w.WriteBytes(deviceId); w.WriteBytes(admissionDigest);
        return SHA384.HashData(w.ToArray());
    }

    public static byte[] AssertionChallenge(AccountChallenge challenge, byte[] binding, byte[] credentialId)
    {
        using var w = new CborCanonicalWriter();
        w.WriteArrayHeader(4); w.WriteText("yinwyr-link-assertion-v1");
        w.WriteBytes(challenge.Nonce); w.WriteBytes(binding); w.WriteBytes(credentialId);
        return SHA256.HashData(w.ToArray());
    }

    public static byte[] DeviceProof(AccountChallenge challenge, byte[] binding, PasskeyCreation credential, ECDsa key)
    {
        using var w = new CborCanonicalWriter();
        w.WriteArrayHeader(5); w.WriteText("yinwyr-link-device-v1");
        w.WriteBytes(challenge.Nonce); w.WriteBytes(binding); w.WriteBytes(credential.CredentialId);
        w.WriteBytes(credential.PublicKey);
        return key.SignData(w.ToArray(), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }
}

public sealed partial class YinwyrWireClient
{
    public Task<AccountChallenge> BeginLinkEnrollmentAsync(byte[] accountId, byte[] deviceId,
        byte[] admissionDigest, CancellationToken ct = default) =>
        BeginAccountChallengeAsync("link", accountId, LinkEnrollmentBinding.Compute(accountId, deviceId, admissionDigest), ct);

    public async Task<AccountSession> CompleteLinkEnrollmentAsync(AccountChallenge challenge, byte[] accountId,
        byte[] deviceId, byte[] admissionDigest, PasskeyCreation credential, PasskeyAssertion assertion,
        ECDsa deviceKey, string? originalChallengeId = null, CancellationToken ct = default)
    {
        ValidateChallenge(challenge);
        ValidateAssertion(assertion, credential.CredentialId);
        if (credential.PublicKey.Length != 65 || credential.PublicKey[0] != 4 ||
            credential.AttestationObject.Length is < 1 or > 8192 || credential.ClientData.Length is < 1 or > 4096 ||
            originalChallengeId is not null && (!Guid.TryParseExact(originalChallengeId,"D",out _) || originalChallengeId == challenge.Id))
            throw new InvalidDataException("Invalid device credential proof.");
        byte[] binding = LinkEnrollmentBinding.Compute(accountId,deviceId,admissionDigest);
        using var w = new CborCanonicalWriter();
        w.WriteMapHeader(originalChallengeId is null ? 10 : 11);
        w.WriteInt(1); w.WriteText(challenge.Id);
        w.WriteInt(2); w.WriteBytes(accountId);
        w.WriteInt(3); w.WriteBytes(deviceId);
        w.WriteInt(4); w.WriteBytes(admissionDigest);
        w.WriteInt(5); w.WriteBytes(credential.AttestationObject);
        w.WriteInt(6); w.WriteBytes(credential.ClientData);
        w.WriteInt(7); w.WriteBytes(assertion.AuthenticatorData);
        w.WriteInt(8); w.WriteBytes(assertion.ClientData);
        w.WriteInt(9); w.WriteBytes(assertion.Signature);
        w.WriteInt(10); w.WriteBytes(LinkEnrollmentBinding.DeviceProof(challenge,binding,credential,deviceKey));
        if (originalChallengeId is not null) { w.WriteInt(11); w.WriteText(originalChallengeId); }
        byte[] body = await SendAccountRequestAsync("/v1/link/enroll",w.ToArray(),ct).ConfigureAwait(false);
        var r = new CborCanonicalReader(body);
        if (r.ReadMapHeader(3) != 3 || r.ReadInt32() != 1) throw InvalidAccountResponse();
        string token = r.ReadText(64);
        if (r.ReadInt32() != 2 || r.ReadText(16) != "linked" || r.ReadInt32() != 3)
            throw InvalidAccountResponse();
        long expires = r.ReadInt64();
        r.EnsureConsumed();
        return ValidateSession(token,expires);
    }
}
