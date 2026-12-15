using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Mls;

namespace Yinwyr.Core.Identity;

public sealed record LinkRequestPayload(
    byte[] RequestId,
    byte[] AccountId,
    string DeviceLabel,
    byte[] DeviceId,
    byte[] ServiceP256PublicKey,
    byte[] MlsSigningMlDsa44PublicKey,
    byte[] ArchiveWriterMlDsa44PublicKey,
    byte[] OneUseKeyPackageMlsMessage,
    byte[] Nonce,
    long ExpiresAtUnixSeconds);

public sealed record LinkApprovalReturn(
    byte[] AccountId,
    byte[] RequestCommitment,
    byte[] RootFingerprint,
    byte[] AdminPublicKeyFingerprint,
    byte[] RosterDigest,
    bool SyncEnabledOnAccount,
    byte[] AdminSignature);

public sealed record ContactInvitation(
    byte[] InvitationId,
    byte[] AccountId,
    byte[] RecoveryPublicKey,
    string Handle,
    string DisplayName,
    byte[] SenderDeviceId,
    byte[] SenderSigningPublicKey,
    byte[] InboxWriteCapability,
    byte[] OneUseKeyPackageMlsMessage,
    long ExpiresAtUnixSeconds,
    byte[] Signature);

public static class PairingCeremony
{
    public const int LinkRequestValiditySeconds = 120;
    public const int InvitationDefaultValiditySeconds = 48 * 3600;

    public static byte[] EncodeLinkRequest(LinkRequestPayload req)
    {
        using var w = new TlsWriter(4096);
        w.WriteUint8(1); // format version
        w.WriteBytes(RequireLen(req.RequestId, 16, nameof(req.RequestId)));
        w.WriteBytes(RequireLen(req.AccountId, 32, nameof(req.AccountId)));
        w.WriteVector(System.Text.Encoding.UTF8.GetBytes(HandleRules.SanitizeDisplayText(req.DeviceLabel, 64)));
        w.WriteBytes(RequireLen(req.DeviceId, 16, nameof(req.DeviceId)));
        w.WriteVector(req.ServiceP256PublicKey);
        w.WriteVector(req.MlsSigningMlDsa44PublicKey);
        w.WriteVector(req.ArchiveWriterMlDsa44PublicKey);
        w.WriteVector(req.OneUseKeyPackageMlsMessage);
        w.WriteBytes(RequireLen(req.Nonce, 16, nameof(req.Nonce)));
        w.WriteUint64(checked((ulong)req.ExpiresAtUnixSeconds));
        return w.ToArray();
    }

    public static LinkRequestPayload DecodeLinkRequest(ReadOnlySpan<byte> bytes, long nowUnixSeconds)
    {
        var r = new TlsReader(bytes);
        if (r.ReadUint8() != 1) throw new InvalidDataException("Unsupported LinkRequest version.");
        byte[] reqId = r.ReadOpaque(16).ToArray();
        byte[] acctId = r.ReadOpaque(32).ToArray();
        string label = HandleRules.SanitizeDisplayText(System.Text.Encoding.UTF8.GetString(r.ReadVector(128)), 64);
        byte[] devId = r.ReadOpaque(16).ToArray();
        byte[] svcPub = r.ReadVector(128).ToArray();
        byte[] mlsPub = r.ReadVector(SignaturePrimitives.MlDsa44PublicKeySize).ToArray();
        byte[] archPub = r.ReadVector(SignaturePrimitives.MlDsa44PublicKeySize).ToArray();
        byte[] kpBytes = r.ReadVector(65_536).ToArray();
        byte[] nonce = r.ReadOpaque(16).ToArray();
        long expires = checked((long)r.ReadUint64());
        r.EnsureConsumed();

        if (expires < nowUnixSeconds)
            throw new InvalidDataException("LinkRequest has expired.");

        // Validate KeyPackage matches MlsSigning key & production suite 0x0020.
        var kp = MlsKeyPackage.DecodeMlsMessage(kpBytes);
        if (!kp.Verify(MlsCipherSuite.PqHybrid0x0020, (ulong)nowUnixSeconds))
            throw new InvalidDataException("LinkRequest KeyPackage failed verification.");
        if (!kp.LeafNode.SignatureKey.AsSpan().SequenceEqual(mlsPub) ||
            !kp.LeafNode.Credential.Identity.AsSpan().SequenceEqual(devId))
            throw new InvalidDataException("LinkRequest KeyPackage does not match device identity.");

        return new LinkRequestPayload(reqId, acctId, label, devId, svcPub, mlsPub, archPub, kpBytes, nonce, expires);
    }

    public static byte[] ComputeRequestCommitment(ReadOnlySpan<byte> encodedLinkRequest) =>
        SHA384.HashData(encodedLinkRequest);

    public static byte[] EncodeAndSignApprovalReturn(
        byte[] adminPrivateSeed,
        byte[] accountId,
        byte[] requestCommitment,
        byte[] recoveryPublicKey,
        byte[] adminPublicKey,
        byte[] rosterDigest,
        bool syncEnabledOnAccount)
    {
        byte[] rootFp = RecoveryKeyCodec.ComputeRootFingerprint(recoveryPublicKey);
        byte[] adminFp = SHA384.HashData(adminPublicKey)[..32];

        using var tbs = new TlsWriter(256);
        tbs.WriteBytes("YINWYR-LINK-RETURN-V1"u8);
        tbs.WriteBytes(RequireLen(accountId, 32, nameof(accountId)));
        tbs.WriteBytes(RequireLen(requestCommitment, 48, nameof(requestCommitment)));
        tbs.WriteBytes(rootFp);
        tbs.WriteBytes(adminFp);
        tbs.WriteBytes(RequireLen(rosterDigest, 48, nameof(rosterDigest)));
        tbs.WriteUint8(syncEnabledOnAccount ? (byte)1 : (byte)0);

        byte[] sig = SignaturePrimitives.Sign(SignatureAlgorithmKind.MlDsa44, adminPrivateSeed, tbs.WrittenSpan);

        using var full = new TlsWriter(2800);
        full.WriteBytes(tbs.WrittenSpan);
        full.WriteVector(sig);
        return full.ToArray();
    }

    public static LinkApprovalReturn VerifyApprovalReturn(
        ReadOnlySpan<byte> bytes,
        ReadOnlySpan<byte> expectedAccountId,
        ReadOnlySpan<byte> expectedRequestCommitment,
        ReadOnlySpan<byte> expectedAdminPublicKey)
    {
        var r = new TlsReader(bytes);
        var prefix = r.ReadOpaque(21);
        if (!prefix.SequenceEqual("YINWYR-LINK-RETURN-V1"u8))
            throw new InvalidDataException("Invalid LinkApprovalReturn tag.");

        byte[] acct = r.ReadOpaque(32).ToArray();
        byte[] comm = r.ReadOpaque(48).ToArray();
        byte[] rootFp = r.ReadOpaque(32).ToArray();
        byte[] adminFp = r.ReadOpaque(32).ToArray();
        byte[] roster = r.ReadOpaque(48).ToArray();
        bool syncEnabled = r.ReadUint8() == 1;
        int tbsEnd = bytes.Length - r.Remaining;
        byte[] sig = r.ReadVector(SignaturePrimitives.MlDsa44SignatureSize).ToArray();
        r.EnsureConsumed();

        if (!acct.AsSpan().SequenceEqual(expectedAccountId) ||
            !comm.AsSpan().SequenceEqual(expectedRequestCommitment))
            throw new InvalidDataException("Approval return does not match this link request.");

        byte[] expectedAdminFp = SHA384.HashData(expectedAdminPublicKey)[..32];
        if (!adminFp.AsSpan().SequenceEqual(expectedAdminFp))
            throw new InvalidDataException("Approval return admin fingerprint mismatch.");

        if (!SignaturePrimitives.Verify(SignatureAlgorithmKind.MlDsa44, expectedAdminPublicKey, bytes[..tbsEnd], sig))
            throw new InvalidDataException("Approval return signature invalid.");

        return new LinkApprovalReturn(acct, comm, rootFp, adminFp, roster, syncEnabled, sig);
    }

    public static byte[] CreateSignedInvitation(
        byte[] senderMlsSigningPrivateSeed,
        byte[] senderMlsSigningPublicKey,
        byte[] senderDeviceId,
        byte[] accountId,
        byte[] recoveryPublicKey,
        string handle,
        string displayName,
        byte[] inboxWriteCapability,
        byte[] oneUseKeyPackageMlsMessage,
        long expiresAtUnixSeconds)
    {
        byte[] inviteId = RandomNumberGenerator.GetBytes(16);
        string normHandle = HandleRules.NormalizeAndValidate(handle);
        string safeName = HandleRules.SanitizeDisplayText(displayName, 64);

        using var tbs = new TlsWriter(8192);
        tbs.WriteBytes("YINWYR-INVITE-V1"u8);
        tbs.WriteBytes(inviteId);
        tbs.WriteBytes(RequireLen(accountId, 32, nameof(accountId)));
        tbs.WriteVector(recoveryPublicKey);
        tbs.WriteVector(System.Text.Encoding.UTF8.GetBytes(normHandle));
        tbs.WriteVector(System.Text.Encoding.UTF8.GetBytes(safeName));
        tbs.WriteBytes(RequireLen(senderDeviceId, 16, nameof(senderDeviceId)));
        tbs.WriteVector(senderMlsSigningPublicKey);
        tbs.WriteBytes(RequireLen(inboxWriteCapability, 32, nameof(inboxWriteCapability)));
        tbs.WriteVector(oneUseKeyPackageMlsMessage);
        tbs.WriteUint64(checked((ulong)expiresAtUnixSeconds));

        byte[] sig = SignaturePrimitives.Sign(SignatureAlgorithmKind.MlDsa44, senderMlsSigningPrivateSeed, tbs.WrittenSpan);

        using var full = new TlsWriter(12000);
        full.WriteBytes(tbs.WrittenSpan);
        full.WriteVector(sig);
        return full.ToArray();
    }

    public static ContactInvitation ParseAndVerifyInvitation(
        ReadOnlySpan<byte> bytes,
        ReadOnlySpan<byte> selfAccountId,
        string expectedOriginCheckPlaceholder,
        long nowUnixSeconds)
    {
        _ = expectedOriginCheckPlaceholder;
        var r = new TlsReader(bytes);
        if (!r.ReadOpaque(16).SequenceEqual("YINWYR-INVITE-V1"u8))
            throw new InvalidDataException("Invalid invitation header.");

        byte[] inviteId = r.ReadOpaque(16).ToArray();
        byte[] accountId = r.ReadOpaque(32).ToArray();
        if (accountId.AsSpan().SequenceEqual(selfAccountId))
            throw new InvalidDataException("Self-invitation rejected.");

        byte[] recoveryPub = r.ReadVector(SignaturePrimitives.MlDsa44PublicKeySize).ToArray();
        string handle = HandleRules.NormalizeAndValidate(System.Text.Encoding.UTF8.GetString(r.ReadVector(64)));
        string displayName = HandleRules.SanitizeDisplayText(System.Text.Encoding.UTF8.GetString(r.ReadVector(256)), 64);
        byte[] senderDevId = r.ReadOpaque(16).ToArray();
        byte[] senderSigPub = r.ReadVector(SignaturePrimitives.MlDsa44PublicKeySize).ToArray();
        byte[] writeCap = r.ReadOpaque(32).ToArray();
        byte[] kpBytes = r.ReadVector(65_536).ToArray();
        long expires = checked((long)r.ReadUint64());
        int tbsEnd = bytes.Length - r.Remaining;
        byte[] sig = r.ReadVector(SignaturePrimitives.MlDsa44SignatureSize).ToArray();
        r.EnsureConsumed();

        if (expires < nowUnixSeconds)
            throw new InvalidDataException("Invitation has expired.");

        if (!SignaturePrimitives.Verify(SignatureAlgorithmKind.MlDsa44, senderSigPub, bytes[..tbsEnd], sig))
            throw new InvalidDataException("Invitation signature invalid.");

        var kp = MlsKeyPackage.DecodeMlsMessage(kpBytes);
        if (!kp.Verify(MlsCipherSuite.PqHybrid0x0020, (ulong)nowUnixSeconds))
            throw new InvalidDataException("Invitation KeyPackage failed verification.");
        if (!kp.LeafNode.SignatureKey.AsSpan().SequenceEqual(senderSigPub) ||
            !kp.LeafNode.Credential.Identity.AsSpan().SequenceEqual(senderDevId))
            throw new InvalidDataException("Invitation KeyPackage does not bind sender signing key and device.");

        return new ContactInvitation(
            inviteId, accountId, recoveryPub, handle, displayName, senderDevId, senderSigPub, writeCap, kpBytes, expires, sig);
    }

    // Deterministic tie-breaker when two contacts invite each other simultaneously:
    // the account with lexicographically smaller AccountId creates the canonical 1:1 MLS group.
    public static bool ShouldCreateCanonicalGroup(ReadOnlySpan<byte> ownAccountId, ReadOnlySpan<byte> peerAccountId) =>
        ownAccountId.SequenceCompareTo(peerAccountId) < 0;

    public static byte[] DeriveCanonicalDirectGroupId(ReadOnlySpan<byte> accountA, ReadOnlySpan<byte> accountB)
    {
        bool aFirst = accountA.SequenceCompareTo(accountB) <= 0;
        using var w = new TlsWriter(96);
        w.WriteBytes("yinwyr-direct-group-v1"u8);
        w.WriteBytes(aFirst ? accountA : accountB);
        w.WriteBytes(aFirst ? accountB : accountA);
        return SHA384.HashData(w.WrittenSpan)[..32];
    }

    private static byte[] RequireLen(byte[] value, int expected, string name)
    {
        if (value.Length != expected)
            throw new ArgumentException($"Expected {expected} bytes for {name}.", name);
        return value;
    }
}
