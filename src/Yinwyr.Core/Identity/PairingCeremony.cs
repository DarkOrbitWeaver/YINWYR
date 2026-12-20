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
    long ExpiresAtUnixSeconds,
    byte[] MailboxCapabilityHash);

public sealed record LinkApprovalReturn(
    byte[] AccountId,
    byte[] RequestCommitment,
    byte[] RootFingerprint,
    byte[] AdminPublicKeyFingerprint,
    byte[] RosterDigest,
    byte[] AdmissionDigest,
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
        w.WriteUint8(2); // binds the mailbox capability hash to the request commitment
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
        w.WriteBytes(RequireLen(req.MailboxCapabilityHash, 32, nameof(req.MailboxCapabilityHash)));
        return w.ToArray();
    }

    public static LinkRequestPayload DecodeLinkRequest(ReadOnlySpan<byte> bytes, long nowUnixSeconds)
    {
        var r = new TlsReader(bytes);
        if (r.ReadUint8() != 2) throw new InvalidDataException("Unsupported LinkRequest version.");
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
        byte[] capabilityHash = r.ReadOpaque(32).ToArray();
        r.EnsureConsumed();

        if (nowUnixSeconds < 0 || expires <= nowUnixSeconds || expires - nowUnixSeconds > LinkRequestValiditySeconds ||
            capabilityHash.All(b => b == 0) || label.Length == 0 ||
            mlsPub.Length != SignaturePrimitives.MlDsa44PublicKeySize || archPub.Length != SignaturePrimitives.MlDsa44PublicKeySize ||
            mlsPub.AsSpan().SequenceEqual(archPub))
            throw new InvalidDataException("Invalid or expired LinkRequest.");

        // Validate KeyPackage matches MlsSigning key & production suite 0x0020.
        var kp = MlsKeyPackage.DecodeMlsMessage(kpBytes);
        if (!kp.Verify(MlsCipherSuite.PqHybrid0x0020, (ulong)nowUnixSeconds))
            throw new InvalidDataException("LinkRequest KeyPackage failed verification.");
        if (!kp.LeafNode.SignatureKey.AsSpan().SequenceEqual(mlsPub) ||
            !kp.LeafNode.Credential.Identity.AsSpan().SequenceEqual(devId))
            throw new InvalidDataException("LinkRequest KeyPackage does not match device identity.");

        return new LinkRequestPayload(reqId, acctId, label, devId, svcPub, mlsPub, archPub, kpBytes, nonce, expires, capabilityHash);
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
        byte[] admissionDigest,
        bool syncEnabledOnAccount)
    {
        byte[] rootFp = RecoveryKeyCodec.ComputeRootFingerprint(recoveryPublicKey);
        byte[] adminFp = SHA384.HashData(adminPublicKey)[..32];

        using var tbs = new TlsWriter(256);
        tbs.WriteBytes("YINWYR-LINK-RETURN-V2"u8);
        tbs.WriteBytes(RequireLen(accountId, 32, nameof(accountId)));
        tbs.WriteBytes(RequireLen(requestCommitment, 48, nameof(requestCommitment)));
        tbs.WriteBytes(rootFp);
        tbs.WriteBytes(adminFp);
        tbs.WriteBytes(RequireLen(rosterDigest, 48, nameof(rosterDigest)));
        tbs.WriteBytes(RequireLen(admissionDigest, 48, nameof(admissionDigest)));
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
        if (!prefix.SequenceEqual("YINWYR-LINK-RETURN-V2"u8))
            throw new InvalidDataException("Invalid LinkApprovalReturn tag.");

        byte[] acct = r.ReadOpaque(32).ToArray();
        byte[] comm = r.ReadOpaque(48).ToArray();
        byte[] rootFp = r.ReadOpaque(32).ToArray();
        byte[] adminFp = r.ReadOpaque(32).ToArray();
        byte[] roster = r.ReadOpaque(48).ToArray();
        byte[] admission = r.ReadOpaque(48).ToArray();
        byte flag = r.ReadUint8();
        if (flag > 1) throw new InvalidDataException("Invalid sync flag.");
        bool syncEnabled = flag == 1;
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

        return new LinkApprovalReturn(acct, comm, rootFp, adminFp, roster, admission, syncEnabled, sig);
    }

    // The return must be obtained from the approving device over an independently
    // authenticated channel. The directory alone cannot establish the root.
    internal static (ControlChainState Chain, ControlPayload Admission, byte[] AdmissionDigest) VerifyAdmission(
        byte[] request, byte[] authenticatedReturn, IReadOnlyList<byte[]> log)
    {
        if (authenticatedReturn.Length is < 261 or > 4096 ||
            !authenticatedReturn.AsSpan(0,21).SequenceEqual("YINWYR-LINK-RETURN-V2"u8))
            throw new InvalidDataException("Invalid approval return.");
        byte[] digest = authenticatedReturn.AsSpan(213,48).ToArray();
        int index = -1;
        for (int i=1;i<log.Count;i++)
            if (ControlRecordCodec.DigestOfRecord(log[i]).AsSpan().SequenceEqual(digest))
            {
                index=i;
                break;
            }
        if (index<1) throw new InvalidDataException("Approval is not in the signed directory.");
        var predecessor=ControlChainState.ReplayLog(log.Take(index).ToArray());
        if (!ControlRecordCodec.TryVerifyWithSigner(log[index],predecessor.AccountId,predecessor.AdminPublicKey,out var admission) ||
            admission.Operation!=ControlRecordType.AddDevice || admission.TargetDevice is not { } device)
            throw new InvalidDataException("Approval is not a signed device admission.");
        var link=DecodeLinkRequest(request,admission.IssuedAtUnixSeconds);
        var returned=VerifyApprovalReturn(authenticatedReturn,link.AccountId,ComputeRequestCommitment(request),predecessor.AdminPublicKey);
        predecessor.ApplySuccessor(log[index]);
        var current=ControlChainState.ReplayLog(log);
        if (!returned.RootFingerprint.AsSpan().SequenceEqual(RecoveryKeyCodec.ComputeRootFingerprint(predecessor.RecoveryPublicKey)) ||
            !returned.RosterDigest.AsSpan().SequenceEqual(predecessor.ComputeRosterDigest()) ||
            returned.SyncEnabledOnAccount!=predecessor.SyncEnabled ||
            !returned.AdmissionDigest.AsSpan().SequenceEqual(digest) ||
            !link.AccountId.AsSpan().SequenceEqual(current.AccountId) ||
            current.IsRetired || current.RecoveryGeneration!=admission.RecoveryGeneration ||
            !device.DeviceId.AsSpan().SequenceEqual(link.DeviceId) || device.Label!=link.DeviceLabel ||
            !device.ServiceP256PublicKey.AsSpan().SequenceEqual(link.ServiceP256PublicKey) ||
            !device.MlsSigningMlDsa44PublicKey.AsSpan().SequenceEqual(link.MlsSigningMlDsa44PublicKey) ||
            !device.ArchiveWriterMlDsa44PublicKey.AsSpan().SequenceEqual(link.ArchiveWriterMlDsa44PublicKey) ||
            admission.MailboxCapabilityHash is not { } hash || !hash.AsSpan().SequenceEqual(link.MailboxCapabilityHash) ||
            !current.ActiveDevices.Any(d=>d.DeviceId.AsSpan().SequenceEqual(link.DeviceId)))
            throw new CryptographicException("Approval does not authorize this active device.");
        return (current,admission,digest);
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
        string safeName = HandleRules.SanitizeContactDisplayName(displayName, normHandle);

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
        string displayName = HandleRules.SanitizeContactDisplayName(
            System.Text.Encoding.UTF8.GetString(r.ReadVector(256)), handle);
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

    public static byte[] DeriveCanonicalDirectGroupId(ReadOnlySpan<byte> accountA, ReadOnlySpan<byte> accountB, ulong generationA=1, ulong generationB=1)
    {
        if(accountA.Length!=32 || accountB.Length!=32 || generationA==0 || generationB==0) throw new ArgumentException("Invalid direct group identity.");
        bool aFirst = accountA.SequenceCompareTo(accountB) <= 0;
        using var w = new TlsWriter(96);
        w.WriteBytes(generationA==1 && generationB==1 ? "yinwyr-direct-group-v1"u8 : "yinwyr-direct-group-v2"u8);
        w.WriteBytes(aFirst ? accountA : accountB);
        w.WriteBytes(aFirst ? accountB : accountA);
        if(generationA!=1 || generationB!=1) { w.WriteUint64(aFirst?generationA:generationB); w.WriteUint64(aFirst?generationB:generationA); }
        return SHA384.HashData(w.WrittenSpan)[..32];
    }

    private static byte[] RequireLen(byte[] value, int expected, string name)
    {
        if (value.Length != expected)
            throw new ArgumentException($"Expected {expected} bytes for {name}.", name);
        return value;
    }
}
