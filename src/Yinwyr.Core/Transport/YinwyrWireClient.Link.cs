using System.Security.Cryptography;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Identity;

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

    public static byte[] DeviceProof(AccountChallenge challenge, byte[] binding, ECDsa key)
    {
        using var w = new CborCanonicalWriter();
        w.WriteArrayHeader(3);
        w.WriteText("yinwyr-link-device-v1");
        w.WriteBytes(challenge.Nonce);
        w.WriteBytes(binding);
        return key.SignData(w.ToArray(), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }
}

public sealed partial class YinwyrWireClient
{
    public Task<AccountChallenge> BeginLinkEnrollmentAsync(byte[] accountId, byte[] deviceId,
        byte[] admissionDigest, CancellationToken ct = default) =>
        BeginAccountChallengeAsync("link", accountId, LinkEnrollmentBinding.Compute(accountId, deviceId, admissionDigest), ct);

    public async Task<LinkEnrollmentSession> CompleteLinkEnrollmentAsync(AccountChallenge challenge, byte[] accountId,
        byte[] deviceId, byte[] admissionDigest, ECDsa deviceKey, CancellationToken ct = default)
    {
        ValidateChallenge(challenge);
        if (accountId.Length != 32 || deviceId.Length != 16 || admissionDigest.Length != 48)
            throw new ArgumentException("Invalid linked device identity.");
        byte[] binding = LinkEnrollmentBinding.Compute(accountId, deviceId, admissionDigest);
        using var w = new CborCanonicalWriter();
        w.WriteMapHeader(5);
        w.WriteInt(1); w.WriteText(challenge.Id);
        w.WriteInt(2); w.WriteBytes(accountId);
        w.WriteInt(3); w.WriteBytes(deviceId);
        w.WriteInt(4); w.WriteBytes(admissionDigest);
        w.WriteInt(5); w.WriteBytes(LinkEnrollmentBinding.DeviceProof(challenge, binding, deviceKey));
        byte[] body = await SendAccountRequestAsync("/v1/link/enroll", w.ToArray(), ct).ConfigureAwait(false);
        var r = new CborCanonicalReader(body);
        if (r.ReadMapHeader(5) != 5 || r.ReadInt32() != 1) throw InvalidAccountResponse();
        string token = r.ReadText(64);
        if (r.ReadInt32() != 2 || r.ReadText(16) != "linked" || r.ReadInt32() != 3) throw InvalidAccountResponse();
        long expires = r.ReadInt64();
        if (r.ReadInt32() != 4) throw InvalidAccountResponse();
        byte[] salt = r.ReadBytes(AccountPassword.SaltLength).ToArray();
        if (r.ReadInt32() != 5) throw InvalidAccountResponse();
        int iterations = r.ReadInt32();
        r.EnsureConsumed();
        if (salt.Length != AccountPassword.SaltLength || iterations != AccountPassword.KdfIterations)
            throw InvalidAccountResponse();
        return new LinkEnrollmentSession(ValidateSession(token, expires), salt, iterations);
    }
}