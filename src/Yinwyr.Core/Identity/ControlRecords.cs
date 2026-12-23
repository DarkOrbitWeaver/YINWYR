using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using System.Text;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Identity;

public enum ControlRecordType : int
{
    Genesis = 1,
    AddDevice = 2,
    RevokeDevice = 3,
    TransferAdmin = 4,
    RenameHandle = 5,
    SetSyncPolicy = 6,
    AdvanceDeletionFloor = 7,
    RetireAccount = 8,
    RecoveryReset = 9,
    SetDiscoveryMode = 10
}

public sealed record DeviceIdentityRecord(
    byte[] DeviceId,
    string Label,
    byte[] ServiceP256PublicKey,
    byte[] MlsSigningMlDsa44PublicKey,
    byte[] ArchiveWriterMlDsa44PublicKey,
    long AddedAtUnixSeconds);

public sealed record ControlPayload(
    int SchemaVersion,
    ControlRecordType Operation,
    byte[] AccountId,
    ulong RecoveryGeneration,
    ulong Sequence,
    byte[] PreviousDigest,
    uint ProtocolFloor,
    byte[] RecoveryPublicKey,
    byte[] AdminPublicKey,
    string Handle,
    DeviceIdentityRecord? TargetDevice,
    byte[]? RevokedDeviceId,
    byte[]? NewAdminPublicKey,
    byte[]? NewAdminAcceptanceSignature,
    bool? SyncEnabled,
    ulong? SyncGeneration,
    ulong? DeletionFloor,
    long IssuedAtUnixSeconds,
    byte[]? MailboxCapabilityHash = null,
    int? DiscoveryMode = null);

public static class ControlRecordCodec
{
    public const int CurrentSchemaVersion = 1;
    public const int ControlPurpose = 1001;
    public const uint CurrentProtocolFloor = 1;

    public static byte[] SignGenesis(
        byte[] recoveryPrivateSeed,
        byte[] recoveryPublicKey,
        byte[] accountId,
        byte[] adminPublicKey,
        string handle,
        DeviceIdentityRecord firstDevice,
        long issuedAtUnixSeconds)
    {
        var payload = new ControlPayload(
            CurrentSchemaVersion,
            ControlRecordType.Genesis,
            accountId,
            RecoveryGeneration: 1,
            Sequence: 0,
            PreviousDigest: [],
            CurrentProtocolFloor,
            recoveryPublicKey,
            adminPublicKey,
            HandleRules.NormalizeAndValidate(handle),
            firstDevice,
            null, null, null,
            SyncEnabled: false,
            SyncGeneration: 0,
            DeletionFloor: 0,
            issuedAtUnixSeconds);

        return SignControl(recoveryPrivateSeed, payload);
    }

    public static byte[] SignAdminAction(
        byte[] adminPrivateSeed,
        ControlPayload payload)
    {
        if (payload.Operation is ControlRecordType.Genesis or ControlRecordType.RecoveryReset)
            throw new ArgumentException("Genesis and RecoveryReset require the offline recovery key.", nameof(payload));
        return SignControl(adminPrivateSeed, payload);
    }

    public static byte[] SignRecoveryReset(
        byte[] recoveryPrivateSeed,
        byte[] recoveryPublicKey,
        byte[] accountId,
        ulong nextRecoveryGeneration,
        byte[] previousDigest,
        byte[] newAdminPublicKey,
        string handle,
        DeviceIdentityRecord replacementDevice,
        ulong preservedDeletionFloor,
        long issuedAtUnixSeconds)
    {
        var payload = new ControlPayload(
            CurrentSchemaVersion,
            ControlRecordType.RecoveryReset,
            accountId,
            nextRecoveryGeneration,
            Sequence: 0,
            previousDigest,
            CurrentProtocolFloor,
            recoveryPublicKey,
            newAdminPublicKey,
            HandleRules.NormalizeAndValidate(handle),
            replacementDevice,
            null, null, null,
            SyncEnabled: false,
            SyncGeneration: 0,
            DeletionFloor: preservedDeletionFloor,
            issuedAtUnixSeconds);

        return SignControl(recoveryPrivateSeed, payload);
    }

    public static byte[] SignAdminHandoverAcceptance(
        byte[] newAdminPrivateSeed,
        byte[] accountId,
        ulong recoveryGeneration,
        ulong sequence,
        byte[] previousDigest)
    {
        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeText("yinwyr-admin-accept-v1")),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeBytes(accountId)),
            (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeUInt(recoveryGeneration)),
            (CborCanonicalWriter.EncodeInt(4), CborCanonicalWriter.EncodeUInt(sequence)),
            (CborCanonicalWriter.EncodeInt(5), CborCanonicalWriter.EncodeBytes(previousDigest)),
        ]);
        byte[] msg = w.ToArray();
        try
        {
            return SignaturePrimitives.Sign(SignatureAlgorithmKind.MlDsa44, newAdminPrivateSeed, msg);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(msg);
        }
    }

    public static bool VerifyAdminHandoverAcceptance(
        byte[] newAdminPublicKey,
        byte[] signature,
        byte[] accountId,
        ulong recoveryGeneration,
        ulong sequence,
        byte[] previousDigest)
    {
        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeText("yinwyr-admin-accept-v1")),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeBytes(accountId)),
            (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeUInt(recoveryGeneration)),
            (CborCanonicalWriter.EncodeInt(4), CborCanonicalWriter.EncodeUInt(sequence)),
            (CborCanonicalWriter.EncodeInt(5), CborCanonicalWriter.EncodeBytes(previousDigest)),
        ]);
        return SignaturePrimitives.Verify(SignatureAlgorithmKind.MlDsa44, newAdminPublicKey, w.ToArray(), signature);
    }

    public static byte[] DigestOfRecord(ReadOnlySpan<byte> coseRecordBytes) => SHA384.HashData(coseRecordBytes);

    private static byte[] SignControl(byte[] signingSeed, ControlPayload payload)
    {
        byte[] rawPayload = EncodePayload(payload);
        byte[] aad = BuildExternalAad(payload.AccountId);
        try
        {
            return CoseControl.Sign(signingSeed, ControlPurpose, payload.SchemaVersion, rawPayload, aad);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rawPayload);
        }
    }

    public static bool TryVerifyGenesis(ReadOnlySpan<byte> coseRecordBytes, out ControlPayload payload)
    {
        payload = null!;
        if (!CoseControl.TryExtractUnverifiedPayload(coseRecordBytes, out int purpose, out int ver, out byte[] raw, out _) ||
            purpose != ControlPurpose || ver < CurrentSchemaVersion)
            return false;

        if (!TryDecodePayload(raw, out var candidate))
            return false;

        if (candidate.Operation != ControlRecordType.Genesis ||
            candidate.RecoveryGeneration != 1 ||
            candidate.Sequence != 0 ||
            candidate.PreviousDigest.Length != 0 || candidate.ProtocolFloor != CurrentProtocolFloor ||
            candidate.TargetDevice is null || candidate.SyncEnabled != false ||
            candidate.SyncGeneration != 0 || candidate.DeletionFloor != 0 ||
            candidate.RevokedDeviceId is not null || candidate.NewAdminPublicKey is not null ||
            candidate.NewAdminAcceptanceSignature is not null)
            return false;

        byte[] aad = BuildExternalAad(candidate.AccountId);
        if (!CoseControl.TryVerifyAndUnwrap(coseRecordBytes, candidate.RecoveryPublicKey, ControlPurpose, CurrentSchemaVersion, out _, out _, aad))
            return false;

        payload = candidate;
        return true;
    }

    public static bool TryVerifyWithSigner(
        ReadOnlySpan<byte> coseRecordBytes,
        ReadOnlySpan<byte> expectedAccountId,
        ReadOnlySpan<byte> expectedSignerPublicKey,
        out ControlPayload payload)
    {
        payload = null!;
        byte[] aad = BuildExternalAad(expectedAccountId);
        if (!CoseControl.TryVerifyAndUnwrap(
                coseRecordBytes, expectedSignerPublicKey, ControlPurpose, CurrentSchemaVersion, out _, out byte[] raw, aad))
            return false;

        if (!TryDecodePayload(raw, out var decoded))
            return false;

        if (!decoded.AccountId.AsSpan().SequenceEqual(expectedAccountId))
            return false;

        payload = decoded;
        return true;
    }

    private static byte[] BuildExternalAad(ReadOnlySpan<byte> accountId)
    {
        byte[] aad = new byte[17 + accountId.Length];
        "yinwyr-control-v1"u8.CopyTo(aad);
        accountId.CopyTo(aad.AsSpan(17));
        return aad;
    }

    public static byte[] EncodePayload(ControlPayload p)
    {
        var entries = new List<(byte[] Key, byte[] Val)>
        {
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeInt((int)p.Operation)),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeBytes(p.AccountId)),
            (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeUInt(p.RecoveryGeneration)),
            (CborCanonicalWriter.EncodeInt(4), CborCanonicalWriter.EncodeUInt(p.Sequence)),
            (CborCanonicalWriter.EncodeInt(5), CborCanonicalWriter.EncodeBytes(p.PreviousDigest)),
            (CborCanonicalWriter.EncodeInt(6), CborCanonicalWriter.EncodeUInt(p.ProtocolFloor)),
            (CborCanonicalWriter.EncodeInt(7), CborCanonicalWriter.EncodeBytes(p.RecoveryPublicKey)),
            (CborCanonicalWriter.EncodeInt(8), CborCanonicalWriter.EncodeBytes(p.AdminPublicKey)),
            (CborCanonicalWriter.EncodeInt(9), CborCanonicalWriter.EncodeText(p.Handle)),
            (CborCanonicalWriter.EncodeInt(17), CborCanonicalWriter.EncodeInt(p.IssuedAtUnixSeconds)),
        };

        if (p.TargetDevice is not null)
            entries.Add((CborCanonicalWriter.EncodeInt(10), EncodeDevice(p.TargetDevice)));
        if (p.RevokedDeviceId is not null)
            entries.Add((CborCanonicalWriter.EncodeInt(11), CborCanonicalWriter.EncodeBytes(p.RevokedDeviceId)));
        if (p.NewAdminPublicKey is not null)
            entries.Add((CborCanonicalWriter.EncodeInt(12), CborCanonicalWriter.EncodeBytes(p.NewAdminPublicKey)));
        if (p.NewAdminAcceptanceSignature is not null)
            entries.Add((CborCanonicalWriter.EncodeInt(13), CborCanonicalWriter.EncodeBytes(p.NewAdminAcceptanceSignature)));
        if (p.SyncEnabled.HasValue)
            entries.Add((CborCanonicalWriter.EncodeInt(14), CborCanonicalWriter.EncodeBool(p.SyncEnabled.Value)));
        if (p.SyncGeneration.HasValue)
            entries.Add((CborCanonicalWriter.EncodeInt(15), CborCanonicalWriter.EncodeUInt(p.SyncGeneration.Value)));
        if (p.DeletionFloor.HasValue)
            entries.Add((CborCanonicalWriter.EncodeInt(16), CborCanonicalWriter.EncodeUInt(p.DeletionFloor.Value)));
        if (p.MailboxCapabilityHash is not null)
            entries.Add((CborCanonicalWriter.EncodeInt(18), CborCanonicalWriter.EncodeBytes(p.MailboxCapabilityHash)));
        if (p.DiscoveryMode.HasValue)
            entries.Add((CborCanonicalWriter.EncodeInt(19), CborCanonicalWriter.EncodeInt(p.DiscoveryMode.Value)));

        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap(entries.ToArray());
        return w.ToArray();
    }

    public static bool TryDecodePayload(ReadOnlySpan<byte> bytes, out ControlPayload payload)
    {
        payload = null!;
        try
        {
            var r = new CborCanonicalReader(bytes);
            int count = r.ReadMapHeader(32);

            ControlRecordType op = 0;
            byte[]? accountId = null;
            ulong recGen = 0, seq = 0, syncGen = 0, delFloor = 0;
            byte[]? prevDigest = null, recPub = null, adminPub = null, revDev = null, newAdmin = null, acceptSig = null, mailboxHash = null;
            uint protoFloor = 0;
            string? handle = null;
            DeviceIdentityRecord? dev = null;
            bool? syncEnabled = null;
            int? discoveryMode = null;
            bool sawSyncGen = false, sawDelFloor = false;
            long issuedAt = 0;
            bool sawOp = false, sawRecGen = false, sawSeq = false, sawFloor = false, sawIssued = false;
            byte[]? prevKey = null;

            for (int i = 0; i < count; i++)
            {
                var keyBytes = r.ReadEncodedMapKeyAndAdvance(out long key);
                if (prevKey is not null && CborCanonicalWriter.CompareCanonicalBytes(prevKey, keyBytes) >= 0)
                    return false;
                prevKey = keyBytes.ToArray();

                switch (key)
                {
                    case 1: op = (ControlRecordType)r.ReadInt32(); sawOp = true; break;
                    case 2: accountId = r.ReadBytes(32).ToArray(); break;
                    case 3: recGen = r.ReadUInt64(); sawRecGen = true; break;
                    case 4: seq = r.ReadUInt64(); sawSeq = true; break;
                    case 5: prevDigest = r.ReadBytes(64).ToArray(); break;
                    case 6: protoFloor = checked((uint)r.ReadUInt64()); sawFloor = true; break;
                    case 7: recPub = r.ReadBytes(SignaturePrimitives.MlDsa44PublicKeySize).ToArray(); break;
                    case 8: adminPub = r.ReadBytes(SignaturePrimitives.MlDsa44PublicKeySize).ToArray(); break;
                    case 9: handle = r.ReadText(64); break;
                    case 10: dev = ReadDevice(ref r); break;
                    case 11: revDev = r.ReadBytes(32).ToArray(); break;
                    case 12: newAdmin = r.ReadBytes(SignaturePrimitives.MlDsa44PublicKeySize).ToArray(); break;
                    case 13: acceptSig = r.ReadBytes(SignaturePrimitives.MlDsa44SignatureSize).ToArray(); break;
                    case 14: syncEnabled = r.ReadBool(); break;
                    case 15: syncGen = r.ReadUInt64(); sawSyncGen = true; break;
                    case 16: delFloor = r.ReadUInt64(); sawDelFloor = true; break;
                    case 17: issuedAt = r.ReadInt64(); sawIssued = true; break;
                    case 18: mailboxHash = r.ReadBytes(32).ToArray(); break;
                    case 19: discoveryMode = r.ReadInt32(); break;
                    default: return false;
                }
            }

            r.EnsureConsumed();

            if (!sawOp || !sawRecGen || !sawSeq || !sawFloor || !sawIssued ||
                accountId is null || accountId.Length != 32 ||
                prevDigest is null ||
                recPub is null || recPub.Length != SignaturePrimitives.MlDsa44PublicKeySize ||
                adminPub is null || adminPub.Length != SignaturePrimitives.MlDsa44PublicKeySize ||
                handle is null || !HandleRules.IsValidNormalized(handle) || HandleRules.IsReservedHandle(handle) ||
                (op == ControlRecordType.AddDevice ? mailboxHash is not { Length: 32 } || mailboxHash.All(b => b == 0) : mailboxHash is not null))
                return false;

            if (recGen == 0 || issuedAt < 0 || protoFloor != CurrentProtocolFloor ||
                prevDigest.Length != (op == ControlRecordType.Genesis ? 0 : 48) ||
                (op is ControlRecordType.Genesis or ControlRecordType.RecoveryReset ? seq != 0 : seq == 0))
                return false;

            int optional = (dev is null ? 0 : 1) | (revDev is null ? 0 : 2) | (newAdmin is null ? 0 : 4) |
                (acceptSig is null ? 0 : 8) | (syncEnabled.HasValue ? 16 : 0) | (sawSyncGen ? 32 : 0) |
                (sawDelFloor ? 64 : 0) | (mailboxHash is null ? 0 : 128) | (discoveryMode is null ? 0 : 256);
            bool valid = op switch
            {
                ControlRecordType.Genesis or ControlRecordType.RecoveryReset => optional == 113 && syncEnabled == false,
                ControlRecordType.AddDevice => optional == 129,
                ControlRecordType.RevokeDevice => optional == 2 && revDev is { Length: 16 },
                ControlRecordType.TransferAdmin => optional == 12 && newAdmin is { Length: SignaturePrimitives.MlDsa44PublicKeySize } &&
                    acceptSig is { Length: SignaturePrimitives.MlDsa44SignatureSize },
                ControlRecordType.RenameHandle or ControlRecordType.RetireAccount => optional == 0,
                ControlRecordType.SetSyncPolicy => optional is 48 or 112,
                ControlRecordType.AdvanceDeletionFloor => optional == 112 && syncEnabled == false && syncGen == delFloor,
                ControlRecordType.SetDiscoveryMode => optional == 256 && discoveryMode is 0 or 1,
                _ => false
            };
            if (!valid) return false;
            payload = new ControlPayload(
                CurrentSchemaVersion, op, accountId, recGen, seq, prevDigest, protoFloor,
                recPub, adminPub, handle, dev, revDev, newAdmin, acceptSig,
                syncEnabled, sawSyncGen ? syncGen : null, sawDelFloor ? delFloor : null, issuedAt, mailboxHash, discoveryMode);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static byte[] EncodeDevice(DeviceIdentityRecord d)
    {
        if (d.DeviceId.Length != 16 ||
            d.MlsSigningMlDsa44PublicKey.Length != SignaturePrimitives.MlDsa44PublicKeySize ||
            d.ArchiveWriterMlDsa44PublicKey.Length != SignaturePrimitives.MlDsa44PublicKeySize)
            throw new InvalidDataException("Invalid device key lengths.");

        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(d.DeviceId)),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeText(HandleRules.SanitizeDisplayText(d.Label, 64))),
            (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeBytes(d.ServiceP256PublicKey)),
            (CborCanonicalWriter.EncodeInt(4), CborCanonicalWriter.EncodeBytes(d.MlsSigningMlDsa44PublicKey)),
            (CborCanonicalWriter.EncodeInt(5), CborCanonicalWriter.EncodeBytes(d.ArchiveWriterMlDsa44PublicKey)),
            (CborCanonicalWriter.EncodeInt(6), CborCanonicalWriter.EncodeInt(d.AddedAtUnixSeconds)),
        ]);
        return w.ToArray();
    }

    private static DeviceIdentityRecord ReadDevice(ref CborCanonicalReader r)
    {
        int count = r.ReadMapHeader(16);
        byte[]? id = null, svc = null, mls = null, arch = null;
        string? label = null;
        long added = 0;
        bool sawAdded = false;
        byte[]? prevKey = null;

        for (int i = 0; i < count; i++)
        {
            var kb = r.ReadEncodedMapKeyAndAdvance(out long key);
            if (prevKey is not null && CborCanonicalWriter.CompareCanonicalBytes(prevKey, kb) >= 0)
                throw new InvalidDataException("Non-canonical device map.");
            prevKey = kb.ToArray();

            switch (key)
            {
                case 1: id = r.ReadBytes(16).ToArray(); break;
                case 2: label = r.ReadText(128); break;
                case 3: svc = r.ReadBytes(128).ToArray(); break;
                case 4: mls = r.ReadBytes(SignaturePrimitives.MlDsa44PublicKeySize).ToArray(); break;
                case 5: arch = r.ReadBytes(SignaturePrimitives.MlDsa44PublicKeySize).ToArray(); break;
                case 6: added = r.ReadInt64(); sawAdded = true; break;
                default: throw new InvalidDataException("Unknown device key.");
            }
        }

        if (id is null || id.Length != 16 || label is null || svc is null || svc.Length < 33 ||
            mls is null || mls.Length != SignaturePrimitives.MlDsa44PublicKeySize ||
            arch is null || arch.Length != SignaturePrimitives.MlDsa44PublicKeySize ||
            !sawAdded)
            throw new InvalidDataException("Incomplete device record.");

        return new DeviceIdentityRecord(id, label, svc, mls, arch, added);
    }
}

public sealed class ReservedNameException(string message) : ArgumentException(message);

public static class HandleRules
{
    private static readonly HashSet<string> ReservedHandles = new(StringComparer.Ordinal)
    {
        "support", "official", "admin", "administrator", "system", "help", "moderator",
        "savedmessages", "saved_messages"
    };

    private static readonly HashSet<string> ReservedDisplayKeys = new(StringComparer.Ordinal)
    {
        "support", "official", "admin", "administrator", "system", "help", "moderator", "savedmessages"
    };

    public static bool IsValidNormalized(string handle)
    {
        if (string.IsNullOrEmpty(handle) || handle.Length is < 3 or > 32)
            return false;
        for (int i = 0; i < handle.Length; i++)
        {
            char c = handle[i];
            bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_';
            if (!ok) return false;
        }
        return true;
    }

    public static bool IsReservedHandle(string handle) =>
        handle.StartsWith("yinwyr", StringComparison.Ordinal) || ReservedHandles.Contains(handle);

    public static bool IsReservedDisplayName(string displayName)
    {
        string key = CompactDisplayKey(displayName);
        return key.Length > 0 && (key.StartsWith("yinwyr", StringComparison.Ordinal) || ReservedDisplayKeys.Contains(key));
    }

    public static string NormalizeAndValidate(string rawHandle)
    {
        string normalized = rawHandle.Trim().ToLowerInvariant();
        if (!IsValidNormalized(normalized))
            throw new ArgumentException("Handle must be 3-32 lowercase ASCII letters, digits, or underscores.", nameof(rawHandle));
        if (IsReservedHandle(normalized))
            throw new ReservedNameException("That username is reserved.");
        return normalized;
    }

    public static string ValidateDisplayName(string rawDisplayName, int maxLength)
    {
        string sanitized = SanitizeDisplayText(rawDisplayName, maxLength);
        if (IsReservedDisplayName(sanitized))
            throw new ReservedNameException("That display name is reserved.");
        return sanitized;
    }

    public static string SanitizeContactDisplayName(string rawDisplayName, string handle)
    {
        string sanitized = SanitizeDisplayText(rawDisplayName, 64);
        return sanitized.Length == 0 || IsReservedDisplayName(sanitized) ? handle : sanitized;
    }

    public static string SanitizeDisplayText(string input, int maxLength)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        string normalized = input.Normalize(System.Text.NormalizationForm.FormC);
        Span<char> buf = stackalloc char[Math.Min(normalized.Length, maxLength)];
        int count = 0;
        foreach (char c in normalized)
        {
            if (char.IsControl(c)) continue;
            // Strip bidirectional override/isolate controls to prevent spoofing in display names/device labels.
            if (c is '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069'))
                continue;
            buf[count++] = c;
            if (count == buf.Length) break;
        }
        return new string(buf[..count]).Trim();
    }

    private static string CompactDisplayKey(string input)
    {
        string normalized = input.Normalize(System.Text.NormalizationForm.FormKD);
        var key = new StringBuilder(normalized.Length);
        foreach (char c in normalized)
        {
            var category = char.GetUnicodeCategory(c);
            if (char.IsLetterOrDigit(c) && category is not (System.Globalization.UnicodeCategory.NonSpacingMark or
                    System.Globalization.UnicodeCategory.SpacingCombiningMark or
                    System.Globalization.UnicodeCategory.EnclosingMark))
                key.Append(char.ToLowerInvariant(c));
        }
        return key.ToString();
    }
}
