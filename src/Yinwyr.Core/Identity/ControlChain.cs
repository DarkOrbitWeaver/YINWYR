using System.Security.Cryptography;

namespace Yinwyr.Core.Identity;

public sealed class ControlChainState
{
    public const int MaxDevicesPerAccount = 3;

    private readonly Dictionary<string, DeviceIdentityRecord> activeDevices = new(StringComparer.Ordinal);
    private readonly HashSet<string> historicalDeviceIds = new(StringComparer.Ordinal);
    private readonly List<DeviceIdentityRecord> removedDevices = [];
    private readonly HashSet<string> eraseLocalDeviceIds = new(StringComparer.Ordinal);
    private readonly Dictionary<(ulong Gen, ulong Seq), byte[]> seenDigests = new();
    private readonly Dictionary<(ulong Gen, ulong Seq), byte[]> acceptedSigners = new();

    public byte[] AccountId { get; }
    public byte[] RecoveryPublicKey { get; }
    public bool NoRecovery { get; }
    public byte[] GenesisDigest { get; }
    // Unique, immutable root identity bytes for fingerprints/safety codes even when recovery is disabled.
    public byte[] RootIdentityMaterial => NoRecovery ? GenesisDigest : RecoveryPublicKey;
    public byte[] AdminPublicKey { get; private set; }
    public string Handle { get; private set; }
    public ulong RecoveryGeneration { get; private set; }
    public ulong Sequence { get; private set; }
    public byte[] HeadDigest { get; private set; }
    public uint ProtocolFloor { get; private set; }
    public bool SyncEnabled { get; private set; }
    public ulong SyncGeneration { get; private set; }
    public ulong DeletionFloor { get; private set; }
    // 0 = anyone who knows the handle can find the account; 1 = only people
    // with an invite. Signed control record, so the service cannot change it.
    public int DiscoveryMode { get; private set; }
    public bool IsRetired { get; private set; }
    public bool IsFrozenEquivocation { get; private set; }

    public IReadOnlyCollection<DeviceIdentityRecord> ActiveDevices => activeDevices.Values;

    private ControlChainState(ControlPayload genesis, byte[] genesisDigest)
    {
        AccountId = genesis.AccountId.ToArray();
        NoRecovery = genesis.NoRecovery == true;
        GenesisDigest = genesisDigest.ToArray();
        RecoveryPublicKey = genesis.RecoveryPublicKey.ToArray();
        AdminPublicKey = genesis.AdminPublicKey.ToArray();
        Handle = genesis.Handle;
        RecoveryGeneration = genesis.RecoveryGeneration;
        Sequence = genesis.Sequence;
        HeadDigest = genesisDigest;
        ProtocolFloor = genesis.ProtocolFloor;
        SyncEnabled = genesis.SyncEnabled ?? false;
        SyncGeneration = genesis.SyncGeneration ?? 0;
        DeletionFloor = genesis.DeletionFloor ?? 0;
        seenDigests[(RecoveryGeneration, Sequence)] = genesisDigest;
        acceptedSigners[(RecoveryGeneration, Sequence)] = NoRecovery ? AdminPublicKey.ToArray() : RecoveryPublicKey.ToArray();

        if (genesis.TargetDevice is null)
            throw new InvalidDataException("Genesis missing initial device.");
        if (!NoRecovery && RecoveryPublicKey.AsSpan().SequenceEqual(AdminPublicKey))
            throw new InvalidDataException("Recovery and administrator keys must be separate.");
        EnsureNoRoleKeyReuse(genesis.TargetDevice);
        string initialId = Convert.ToHexString(genesis.TargetDevice.DeviceId);
        historicalDeviceIds.Add(initialId);
        activeDevices[initialId] = genesis.TargetDevice;
    }

    public static ControlChainState FromGenesis(ReadOnlySpan<byte> coseGenesisBytes)
    {
        if (!ControlRecordCodec.TryVerifyGenesis(coseGenesisBytes, out var payload))
            throw new InvalidDataException("Invalid genesis control record.");
        if (payload.TargetDevice is null)
            throw new InvalidDataException("Genesis missing first device.");
        return new ControlChainState(payload, ControlRecordCodec.DigestOfRecord(coseGenesisBytes));
    }

    public static ControlChainState ReplayLog(IReadOnlyList<byte[]> orderedRecords)
    {
        if (orderedRecords.Count == 0)
            throw new InvalidDataException("Empty control log.");
        var state = FromGenesis(orderedRecords[0]);
        for (int i = 1; i < orderedRecords.Count; i++)
        {
            byte[] previous = state.HeadDigest;
            state.ApplySuccessor(orderedRecords[i]);
            if (previous.AsSpan().SequenceEqual(state.HeadDigest))
                throw new InvalidDataException("Repeated record in control log.");
        }
        return state;
    }

    public ControlPayload ApplySuccessor(ReadOnlySpan<byte> coseRecordBytes)
    {
        if (IsFrozenEquivocation)
            throw new InvalidOperationException("Account control chain is frozen due to detected equivocation.");
        if (IsRetired)
            throw new InvalidOperationException("Account is permanently retired.");

        byte[] digest = ControlRecordCodec.DigestOfRecord(coseRecordBytes);

        // First peek unverified payload only to determine whether this is a RecoveryReset/RetireAccount vs admin action.
        if (!Encoding.CoseControl.TryExtractUnverifiedPayload(coseRecordBytes, out int purpose, out int ver, out byte[] raw, out _) ||
            purpose != ControlRecordCodec.ControlPurpose || ver < ControlRecordCodec.CurrentSchemaVersion ||
            !ControlRecordCodec.TryDecodePayload(raw, out var peek))
            throw new InvalidDataException("Malformed COSE control record.");

        if (!peek.AccountId.AsSpan().SequenceEqual(AccountId))
            throw new InvalidDataException("Control record account mismatch.");

        // Check equivocation (competing sibling at already-seen (RecoveryGeneration, Sequence)).
        if (seenDigests.TryGetValue((peek.RecoveryGeneration, peek.Sequence), out byte[]? existingDigest))
        {
            if (existingDigest.AsSpan().SequenceEqual(digest))
                return peek; // Idempotent replay of exact same accepted record

            // Verify signature before freezing so random garbage cannot DoS a local log.
            byte[] keyToCheck = acceptedSigners[(peek.RecoveryGeneration, peek.Sequence)];
            if (ControlRecordCodec.TryVerifyWithSigner(coseRecordBytes, AccountId, keyToCheck, out _))
            {
                IsFrozenEquivocation = true;
                throw new InvalidDataException("Competing sibling control record detected; account frozen.");
            }
            throw new InvalidDataException("Invalid competing control record.");
        }

        if (peek.ProtocolFloor < ProtocolFloor || peek.ProtocolFloor > ControlRecordCodec.CurrentProtocolFloor)
            throw new InvalidDataException("Protocol floor cannot regress.");

        if (peek.Operation == ControlRecordType.RecoveryReset)
            return ApplyRecoveryReset(coseRecordBytes, digest);

        // Ordinary admin action
        if (!ControlRecordCodec.TryVerifyWithSigner(coseRecordBytes, AccountId, AdminPublicKey, out var verified))
            throw new InvalidDataException("Control record signature invalid for current administrator.");

        if (verified.RecoveryGeneration != RecoveryGeneration ||
            verified.Sequence != Sequence + 1 ||
            !verified.PreviousDigest.AsSpan().SequenceEqual(HeadDigest))
            throw new InvalidDataException("Control record does not chain from current head.");

        if ((verified.NoRecovery == true) != NoRecovery ||
            !verified.RecoveryPublicKey.AsSpan().SequenceEqual(RecoveryPublicKey) ||
            !verified.AdminPublicKey.AsSpan().SequenceEqual(AdminPublicKey))
            throw new InvalidDataException("Ordinary control record must bind the current authority keys.");
        if (verified.Operation != ControlRecordType.RenameHandle && verified.Handle != Handle)
            throw new InvalidDataException("Handle change requires a rename record.");
        byte[] signer = AdminPublicKey.ToArray();

        ApplyVerifiedAdminOperation(verified);
        acceptedSigners[(verified.RecoveryGeneration, verified.Sequence)] = signer;
        Sequence = verified.Sequence;
        HeadDigest = digest;
        ProtocolFloor = verified.ProtocolFloor;
        seenDigests[(RecoveryGeneration, Sequence)] = digest;
        return verified;
    }

    private ControlPayload ApplyRecoveryReset(ReadOnlySpan<byte> coseRecordBytes, byte[] digest)
    {
        if (NoRecovery)
            throw new InvalidDataException("Recovery is permanently disabled for this account.");
        if (!ControlRecordCodec.TryVerifyWithSigner(coseRecordBytes, AccountId, RecoveryPublicKey, out var verified))
            throw new InvalidDataException("RecoveryReset signature invalid.");

        if (verified.RecoveryGeneration != checked(RecoveryGeneration + 1) || verified.Sequence != 0)
            throw new InvalidDataException("RecoveryReset must strictly advance recovery generation and reset sequence to 0.");

        if (!verified.PreviousDigest.AsSpan().SequenceEqual(HeadDigest))
            throw new InvalidDataException("RecoveryReset must bind current head digest.");

        if (verified.TargetDevice is null)
            throw new InvalidDataException("RecoveryReset requires replacement device.");

        if ((verified.DeletionFloor ?? 0) <= Math.Max(DeletionFloor, SyncGeneration) || verified.SyncGeneration != 0 || verified.Handle != Handle)
            throw new InvalidDataException("RecoveryReset must retire prior history and preserve the account handle.");

        if (!verified.RecoveryPublicKey.AsSpan().SequenceEqual(RecoveryPublicKey) ||
            verified.AdminPublicKey.AsSpan().SequenceEqual(RecoveryPublicKey) ||
            verified.AdminPublicKey.AsSpan().SequenceEqual(AdminPublicKey) || verified.SyncEnabled != false)
            throw new InvalidDataException("Invalid recovery authority or sync state.");
        EnsureNoRoleKeyReuse(verified.TargetDevice, verified.AdminPublicKey);
        string replacementId = Convert.ToHexString(verified.TargetDevice.DeviceId);
        if (historicalDeviceIds.Contains(replacementId))
            throw new InvalidDataException("Recovery requires a new device identity.");
        activeDevices.Clear();
        removedDevices.Clear();
        eraseLocalDeviceIds.Clear();
        historicalDeviceIds.Add(replacementId);
        activeDevices[replacementId] = verified.TargetDevice;
        AdminPublicKey = verified.AdminPublicKey.ToArray();
        Handle = verified.Handle;
        RecoveryGeneration = verified.RecoveryGeneration;
        Sequence = 0;
        HeadDigest = digest;
        ProtocolFloor = verified.ProtocolFloor;
        SyncEnabled = false;
        SyncGeneration = Math.Max(SyncGeneration, verified.SyncGeneration ?? 0);
        DeletionFloor = Math.Max(DeletionFloor, verified.DeletionFloor ?? 0);
        seenDigests[(RecoveryGeneration, Sequence)] = digest;
        acceptedSigners[(RecoveryGeneration, Sequence)] = RecoveryPublicKey.ToArray();
        return verified;
    }

    private void ApplyVerifiedAdminOperation(ControlPayload p)
    {
        switch (p.Operation)
        {
            case ControlRecordType.AddDevice:
                var dev = p.TargetDevice ?? throw new InvalidDataException("AddDevice missing TargetDevice.");
                string addKey = Convert.ToHexString(dev.DeviceId);
                if (historicalDeviceIds.Contains(addKey))
                    throw new InvalidDataException("Device ID already used.");
                if (activeDevices.Count >= MaxDevicesPerAccount)
                    throw new InvalidDataException($"Maximum {MaxDevicesPerAccount} active devices exceeded.");
                EnsureNoRoleKeyReuse(dev);
                historicalDeviceIds.Add(addKey);
                activeDevices[addKey] = dev;
                // multi-device keeps online sync on so linked devices stay in sync
                if (activeDevices.Count > 1)
                {
                    SyncEnabled = true;
                    SyncGeneration = Math.Max(SyncGeneration, checked(DeletionFloor + 1));
                }
                break;

            case ControlRecordType.RevokeDevice:
                byte[] revId = p.RevokedDeviceId ?? throw new InvalidDataException("RevokeDevice missing RevokedDeviceId.");
                string revKey = Convert.ToHexString(revId);
                if (!activeDevices.TryGetValue(revKey, out var removed))
                    throw new InvalidDataException("Cannot revoke non-existent device.");
                if (activeDevices.Count == 1)
                    throw new InvalidDataException("Cannot revoke last remaining device without account retirement.");
                activeDevices.Remove(revKey);
                removedDevices.Add(removed);
                if (p.EraseLocal == true) eraseLocalDeviceIds.Add(revKey);
                break;

            case ControlRecordType.TransferAdmin:
                byte[] newAdmin = p.NewAdminPublicKey ?? throw new InvalidDataException("TransferAdmin missing NewAdminPublicKey.");
                byte[] acceptSig = p.NewAdminAcceptanceSignature ?? throw new InvalidDataException("TransferAdmin missing acceptance signature.");
                if ((!NoRecovery && newAdmin.AsSpan().SequenceEqual(RecoveryPublicKey)) || newAdmin.AsSpan().SequenceEqual(AdminPublicKey) ||
                    activeDevices.Values.Any(d => newAdmin.AsSpan().SequenceEqual(d.MlsSigningMlDsa44PublicKey) ||
                        newAdmin.AsSpan().SequenceEqual(d.ArchiveWriterMlDsa44PublicKey)))
                    throw new InvalidDataException("New administrator must have a distinct key.");
                if (p.NewAdminDeviceId is { } newAdminDev && !activeDevices.ContainsKey(Convert.ToHexString(newAdminDev)))
                    throw new InvalidDataException("New administrator device must be active on this account.");
                if (!ControlRecordCodec.VerifyAdminHandoverAcceptance(
                        newAdmin, acceptSig, AccountId, p.RecoveryGeneration, p.Sequence, p.PreviousDigest))
                    throw new InvalidDataException("Invalid new administrator handover acceptance signature.");
                AdminPublicKey = newAdmin.ToArray();
                break;

            case ControlRecordType.RenameHandle:
                Handle = HandleRules.NormalizeAndValidate(p.Handle);
                break;

            case ControlRecordType.SetSyncPolicy:
                bool enable = p.SyncEnabled ?? throw new InvalidDataException("SetSyncPolicy missing SyncEnabled.");
                ulong nextGen = p.SyncGeneration ?? throw new InvalidDataException("SetSyncPolicy missing SyncGeneration.");
                if (p.DeletionFloor is { } declaredFloor && declaredFloor != DeletionFloor)
                    throw new InvalidDataException("Sync policy cannot change the deletion floor.");
                if (nextGen <= DeletionFloor && enable)
                    throw new InvalidDataException("Cannot enable sync at or below deletion floor.");
                if (nextGen < SyncGeneration)
                    throw new InvalidDataException("SyncGeneration cannot regress.");
                if (!enable && activeDevices.Count > 1)
                    throw new InvalidDataException("Online sync stays on while multiple devices are linked.");
                SyncEnabled = enable;
                SyncGeneration = nextGen;
                break;

            case ControlRecordType.AdvanceDeletionFloor:
                ulong nextFloor = p.DeletionFloor ?? throw new InvalidDataException("AdvanceDeletionFloor missing DeletionFloor.");
                if (nextFloor <= DeletionFloor || nextFloor < SyncGeneration)
                    throw new InvalidDataException("DeletionFloor must strictly advance past current sync generation.");
                if (activeDevices.Count > 1)
                    throw new InvalidDataException("Cannot turn off online sync while multiple devices are linked.");
                DeletionFloor = nextFloor;
                SyncGeneration = nextFloor;
                SyncEnabled = false;
                break;

            case ControlRecordType.RetireAccount:
                ulong retirementFloor = Math.Max(DeletionFloor, checked(SyncGeneration + 1));
                activeDevices.Clear();
                SyncEnabled = false;
                DeletionFloor = retirementFloor;
                IsRetired = true;
                break;

            case ControlRecordType.SetDiscoveryMode:
                int discoveryMode = p.DiscoveryMode ?? throw new InvalidDataException("SetDiscoveryMode missing DiscoveryMode.");
                if (discoveryMode is not (0 or 1))
                    throw new InvalidDataException("Invalid discovery mode.");
                DiscoveryMode = discoveryMode;
                break;

            default:
                throw new InvalidDataException($"Unsupported admin control operation: {p.Operation}");
        }
    }

    private void EnsureNoRoleKeyReuse(DeviceIdentityRecord dev, byte[]? replacementAdmin = null)
    {
        if ((replacementAdmin is not null && (dev.MlsSigningMlDsa44PublicKey.AsSpan().SequenceEqual(replacementAdmin) ||
             dev.ArchiveWriterMlDsa44PublicKey.AsSpan().SequenceEqual(replacementAdmin))) ||
            dev.MlsSigningMlDsa44PublicKey.AsSpan().SequenceEqual(AdminPublicKey) ||
            dev.MlsSigningMlDsa44PublicKey.AsSpan().SequenceEqual(RecoveryPublicKey) ||
            dev.ArchiveWriterMlDsa44PublicKey.AsSpan().SequenceEqual(AdminPublicKey) ||
            dev.ArchiveWriterMlDsa44PublicKey.AsSpan().SequenceEqual(RecoveryPublicKey) ||
            dev.MlsSigningMlDsa44PublicKey.AsSpan().SequenceEqual(dev.ArchiveWriterMlDsa44PublicKey))
            throw new InvalidDataException("Key role separation violated.");

        foreach (var existing in activeDevices.Values)
        {
            if (existing.ServiceP256PublicKey.AsSpan().SequenceEqual(dev.ServiceP256PublicKey) ||
                existing.MlsSigningMlDsa44PublicKey.AsSpan().SequenceEqual(dev.MlsSigningMlDsa44PublicKey) ||
                existing.MlsSigningMlDsa44PublicKey.AsSpan().SequenceEqual(dev.ArchiveWriterMlDsa44PublicKey) ||
                existing.ArchiveWriterMlDsa44PublicKey.AsSpan().SequenceEqual(dev.MlsSigningMlDsa44PublicKey) ||
                existing.ArchiveWriterMlDsa44PublicKey.AsSpan().SequenceEqual(dev.ArchiveWriterMlDsa44PublicKey))
                throw new InvalidDataException("Duplicate device public key rejected.");
        }
    }

    public bool ShouldEraseLocal(ReadOnlySpan<byte> deviceId) =>
        deviceId.Length == 16 && eraseLocalDeviceIds.Contains(Convert.ToHexString(deviceId));

    public bool IsAuthorizedMlsLeaf(ReadOnlySpan<byte> mlsSignaturePublicKey, ReadOnlySpan<byte> credentialIdentity)
    {
        if (IsRetired || IsFrozenEquivocation) return false;
        return Contains(activeDevices.Values, mlsSignaturePublicKey, credentialIdentity);
    }

    // Also true for a device that was removed since the last recovery. A group's older steps can still contain it, but
    // nothing may be sent to a group that does.
    internal bool IsPastOrPresentMlsLeaf(ReadOnlySpan<byte> mlsSignaturePublicKey, ReadOnlySpan<byte> credentialIdentity) =>
        IsAuthorizedMlsLeaf(mlsSignaturePublicKey, credentialIdentity) ||
        (!IsRetired && !IsFrozenEquivocation && Contains(removedDevices, mlsSignaturePublicKey, credentialIdentity));

    private static bool Contains(IEnumerable<DeviceIdentityRecord> devices, ReadOnlySpan<byte> mlsSignaturePublicKey,
        ReadOnlySpan<byte> credentialIdentity)
    {
        foreach (var d in devices)
            if (d.MlsSigningMlDsa44PublicKey.AsSpan().SequenceEqual(mlsSignaturePublicKey) &&
                d.DeviceId.AsSpan().SequenceEqual(credentialIdentity))
                return true;
        return false;
    }

    public byte[] ComputeRosterDigest()
    {
        var ids = activeDevices.Values
            .Select(d => d.DeviceId)
            .OrderBy(id => Convert.ToHexString(id), StringComparer.Ordinal)
            .ToArray();

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA384);
        sha.AppendData(AccountId);
        sha.AppendData(AdminPublicKey);
        foreach (var id in ids)
        {
            sha.AppendData(id);
            var dev = activeDevices[Convert.ToHexString(id)];
            sha.AppendData(dev.MlsSigningMlDsa44PublicKey);
        }
        return sha.GetHashAndReset();
    }
}
