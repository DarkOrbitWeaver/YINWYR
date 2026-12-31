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
    int? DiscoveryMode = null,
    bool? EraseLocal = null,
    bool? NoRecovery = null,
    byte[]? NewAdminDeviceId = null);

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

    public static byte[] SignGenesisNoRecovery(
        byte[] adminPrivateSeed,
        byte[] adminPublicKey,
        byte[] accountId,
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
            RecoveryPublicKey: [],
            adminPublicKey,
            HandleRules.NormalizeAndValidate(handle),
            firstDevice,
            null, null, null,
            SyncEnabled: false,
            SyncGeneration: 0,
            DeletionFloor: 0,
            issuedAtUnixSeconds,
            NoRecovery: true);

        return SignControl(adminPrivateSeed, payload);
    }

    public static byte[] SignAdminAction(
        byte[] adminPrivateSeed,
        ControlPayload payload)
    {
        if (payload.Operation is ControlRecordType.Genesis or ControlRecordType.RecoveryReset)
            throw new ArgumentException("Genesis and RecoveryReset require their dedicated signing paths.", nameof(payload));
        if (payload.NoRecovery == true && payload.RecoveryPublicKey.Length != 0)
            throw new ArgumentException("NoRecovery records cannot carry a recovery key.", nameof(payload));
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
        byte[] genesisSigner = candidate.NoRecovery == true ? candidate.AdminPublicKey : candidate.RecoveryPublicKey;
        if (!CoseControl.TryVerifyAndUnwrap(coseRecordBytes, genesisSigner, ControlPurpose, CurrentSchemaVersion, out _, out _, aad))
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
        if (p.EraseLocal == true)
            entries.Add((CborCanonicalWriter.EncodeInt(20), CborCanonicalWriter.EncodeBool(true)));
        if (p.NoRecovery == true)
            entries.Add((CborCanonicalWriter.EncodeInt(21), CborCanonicalWriter.EncodeBool(true)));
        if (p.NewAdminDeviceId is not null)
            entries.Add((CborCanonicalWriter.EncodeInt(22), CborCanonicalWriter.EncodeBytes(p.NewAdminDeviceId)));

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
            bool? eraseLocal = null;
            bool? noRecovery = null;
            byte[]? newAdminDeviceId = null;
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
                    case 20: eraseLocal = r.ReadBool(); break;
                    case 21: noRecovery = r.ReadBool(); break;
                    case 22: newAdminDeviceId = r.ReadBytes(16).ToArray(); break;
                    default: return false;
                }
            }

            r.EnsureConsumed();

            bool isNoRecovery = noRecovery == true;
            if (noRecovery.HasValue && !isNoRecovery)
                return false;
            if (!sawOp || !sawRecGen || !sawSeq || !sawFloor || !sawIssued ||
                accountId is null || accountId.Length != 32 ||
                prevDigest is null ||
                recPub is null || recPub.Length != (isNoRecovery ? 0 : SignaturePrimitives.MlDsa44PublicKeySize) ||
                adminPub is null || adminPub.Length != SignaturePrimitives.MlDsa44PublicKeySize ||
                (isNoRecovery && op == ControlRecordType.RecoveryReset) ||
                handle is null || !HandleRules.IsValidNormalized(handle) || HandleRules.IsReservedHandle(handle) ||
                (op == ControlRecordType.AddDevice ? mailboxHash is not { Length: 32 } || mailboxHash.All(b => b == 0) : mailboxHash is not null))
                return false;

            if (recGen == 0 || issuedAt < 0 || protoFloor != CurrentProtocolFloor ||
                prevDigest.Length != (op == ControlRecordType.Genesis ? 0 : 48) ||
                (op is ControlRecordType.Genesis or ControlRecordType.RecoveryReset ? seq != 0 : seq == 0))
                return false;

            if (newAdminDeviceId is not null && (op != ControlRecordType.TransferAdmin || newAdminDeviceId.Length != 16))
                return false;
            int optional = (dev is null ? 0 : 1) | (revDev is null ? 0 : 2) | (newAdmin is null ? 0 : 4) |
                (acceptSig is null ? 0 : 8) | (syncEnabled.HasValue ? 16 : 0) | (sawSyncGen ? 32 : 0) |
                (sawDelFloor ? 64 : 0) | (mailboxHash is null ? 0 : 128) | (discoveryMode is null ? 0 : 256) |
                (eraseLocal.HasValue ? 512 : 0);
            bool valid = op switch
            {
                ControlRecordType.Genesis or ControlRecordType.RecoveryReset => optional == 113 && syncEnabled == false,
                ControlRecordType.AddDevice => optional == 129,
                ControlRecordType.RevokeDevice => optional is 2 or 514 && revDev is { Length: 16 },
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
                syncEnabled, sawSyncGen ? syncGen : null, sawDelFloor ? delFloor : null, issuedAt, mailboxHash, discoveryMode, eraseLocal, noRecovery, newAdminDeviceId);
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
        "support", "official", "officialsupport", "supportteam", "admin", "administrator", "system", "help", "moderator", "savedmessages"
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

    public static bool TryValidateCleanDisplayName(string rawDisplayName, out string clean, out string error, int maxLength = 40)
    {
        clean = string.Empty;
        if (string.IsNullOrWhiteSpace(rawDisplayName))
        {
            error = "Enter a display name.";
            return false;
        }

        string normalized = rawDisplayName.Normalize(System.Text.NormalizationForm.FormC).Trim();
        var sb = new StringBuilder(normalized.Length);
        int letterOrDigitCount = 0;
        int emojiCount = 0;
        int combiningRun = 0;
        bool lastWasSpace = false;
        bool prevWasEmoji = false;
        bool afterZwj = false;

        foreach (var rune in normalized.EnumerateRunes())
        {
            int v = rune.Value;
            if (IsInvisibleOrSpoofRune(v))
            {
                error = "Remove invisible or special formatting characters.";
                return false;
            }
            if (v == 0x200D) // ZWJ allowed only to join adjacent emoji glyphs (e.g., 🧑‍🍳)
            {
                if (!prevWasEmoji)
                {
                    error = "Remove invisible or special formatting characters.";
                    return false;
                }
                sb.Append(rune.ToString());
                combiningRun = 0;
                afterZwj = true;
                continue;
            }
            if (v is 0xFE0F or 0xFE0E) // Emoji variation selector allowed only right after an emoji base
            {
                if (!prevWasEmoji)
                {
                    error = "Remove unsupported symbols.";
                    return false;
                }
                sb.Append(rune.ToString());
                continue;
            }
            if (v is >= 0x1F3FB and <= 0x1F3FF) // Skin-tone modifier right after an emoji base
            {
                if (!prevWasEmoji)
                {
                    error = "Remove unsupported symbols.";
                    return false;
                }
                sb.Append(rune.ToString());
                continue;
            }
            if (IsKnownEmojiRune(v))
            {
                if (afterZwj || (v is >= 0x1F1E6 and <= 0x1F1FF && prevWasEmoji))
                {
                    // Continuation of a ZWJ sequence or second regional indicator in a flag emoji.
                }
                else
                {
                    emojiCount++;
                    if (emojiCount > 3)
                    {
                        error = "Use up to 3 emojis.";
                        return false;
                    }
                }
                sb.Append(rune.ToString());
                lastWasSpace = false;
                prevWasEmoji = true;
                afterZwj = false;
                combiningRun = 0;
                continue;
            }

            afterZwj = false;

            if (Rune.IsWhiteSpace(rune))
            {
                if (!lastWasSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
                prevWasEmoji = false;
                combiningRun = 0;
                continue;
            }

            var cat = Rune.GetUnicodeCategory(rune);
            if (cat is System.Globalization.UnicodeCategory.NonSpacingMark or
                System.Globalization.UnicodeCategory.SpacingCombiningMark or
                System.Globalization.UnicodeCategory.EnclosingMark)
            {
                combiningRun++;
                if (combiningRun > 2 || sb.Length == 0 || prevWasEmoji)
                {
                    error = "Remove excessive accents or symbols.";
                    return false;
                }
                sb.Append(rune.ToString());
                continue;
            }

            if (Rune.IsLetterOrDigit(rune))
            {
                letterOrDigitCount++;
                sb.Append(rune.ToString());
                lastWasSpace = false;
                prevWasEmoji = false;
                combiningRun = 0;
                continue;
            }

            if (v is '\'' or '’' or '-' or '.' or '_')
            {
                sb.Append(rune.ToString());
                lastWasSpace = false;
                prevWasEmoji = false;
                combiningRun = 0;
                continue;
            }

            error = "Use letters, numbers, spaces, basic punctuation, or up to 3 emojis.";
            return false;
        }

        string candidate = sb.ToString().Trim();
        if (candidate.Length == 0 || letterOrDigitCount == 0)
        {
            error = "Include at least one letter or number.";
            return false;
        }
        if (candidate.Length > maxLength)
        {
            error = $"Use {maxLength} characters or fewer.";
            return false;
        }
        if (IsReservedDisplayName(candidate))
        {
            error = "That display name is reserved.";
            return false;
        }

        clean = candidate;
        error = string.Empty;
        return true;
    }

    private static bool IsInvisibleOrSpoofRune(int v) =>
        v <= 0x1F || (v is >= 0x7F and <= 0x9F) ||
        v is 0x00AD or 0x034F or 0x061C or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or 0x180E or
            0x200B or 0x200C or 0x200E or 0x200F or 0x2060 or 0x2800 or 0x3164 or 0xFEFF or 0xFFA0 ||
        v is >= 0x202A and <= 0x202E ||
        v is >= 0x2066 and <= 0x2069;

    private static bool IsKnownEmojiRune(int v) =>
        v is >= 0x1F300 and <= 0x1FAFF ||
        v is >= 0x2600 and <= 0x27BF ||
        v is >= 0x2B00 and <= 0x2BFF ||
        v is 0x231A or 0x231B or 0x23E9 or 0x23EA or 0x23F0 or 0x23F3 or 0x25FD or 0x25FE or
            0x2764 or 0x2728 or 0x2B50 or 0x2B55 or 0x3030 or 0x303D or 0x3297 or 0x3299;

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
            // Strip invisible fillers, zero-width chars, and bidirectional override/isolate controls.
            if (IsInvisibleOrSpoofRune(c))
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
