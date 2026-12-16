using System.Security.Cryptography;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Mls;

internal readonly record struct MlsReceiveMetadata(
    ulong Epoch,
    uint SenderLeaf,
    uint Generation,
    uint NextGeneration,
    uint SkippedFromGeneration,
    uint SkippedCount,
    int RemainingChainSkippedCount,
    bool UsedPreviousEpoch,
    bool ConsumedSavedKey);

internal readonly record struct MlsRatchetFailure(
    MlsRatchetFailureKind Kind,
    ulong Epoch,
    uint SenderLeaf,
    uint ExpectedGeneration,
    uint ReceivedGeneration,
    string Message);

internal enum MlsOpenStatus
{
    Opened = 0,
    EpochUnavailable = 1,
    ClockRollback = 2,
    RatchetRejected = 3,
    AuthenticationOrFormatFailed = 4
}

internal readonly record struct MlsOpenResult(
    MlsOpenStatus Status,
    AuthenticatedContent? Content,
    MlsReceiveMetadata Metadata,
    MlsRatchetFailure? RatchetFailure,
    string? ErrorMessage);

public sealed partial class MlsGroupSession
{
    internal const long PreviousReceiveLifetimeSeconds = 24 * 60 * 60;
    internal const int MaxPreviousReceiveStateBytes = 262_144;
    private const byte PreviousReceiveFormatVersion = 1;
    private const int DigestSize = 48;

    private PreviousEpochReceiver? previousReceiver;

    internal bool HasPreviousReceiveState => previousReceiver is not null;
    internal bool PreviousReceiveChanged { get; private set; }
    internal bool ActiveStateChanged { get; private set; }
    internal int ActiveSavedReceiveKeyCount => secretTree.TotalSkippedKeys;
    internal int PreviousSavedReceiveKeyCount => previousReceiver?.SkippedCount ?? 0;
    internal int SavedReceiveKeyCount => secretTree.TotalSkippedKeys + (previousReceiver?.SkippedCount ?? 0);
    internal bool IsOwnApplicationSenderExhausted =>
        secretTree.GetChain(OwnLeafIndex, ContentType.Application).NextGeneration == uint.MaxValue;

    internal ulong PreviousReceiveEpoch => previousReceiver?.Context.Epoch
        ?? throw new InvalidOperationException("Previous receive state unavailable.");

    internal long PreviousReceiveRetainedAt => previousReceiver?.RetainedAt
        ?? throw new InvalidOperationException("Previous receive state unavailable.");

    internal long PreviousReceiveLastSeenAt => previousReceiver?.LastSeenAt
        ?? throw new InvalidOperationException("Previous receive state unavailable.");

    internal byte[] PreviousReceiveParentDigest => previousReceiver?.ParentDigest.ToArray()
        ?? throw new InvalidOperationException("Previous receive state unavailable.");

    internal int CountRemoteApplicationSkippedKeys()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        int total = 0;
        for (int i = 0; i < Tree.LeafCount; i++)
        {
            if ((uint)i == OwnLeafIndex || Tree.GetLeaf(i) is null) continue;
            total += secretTree.GetChain((uint)i, ContentType.Application).SkippedCount;
        }
        return total;
    }

    internal byte[]? CapturePreviousReceiveState(MlsGroupSession parent, long now) =>
        CapturePreviousReceiveState(parent, now, out _);

    // Keep only other members' application ratchets and the parent sender-data secret.
    // No local sender chain, handshake chain, signing key, tree private key or epoch derivation secret.
    internal byte[]? CapturePreviousReceiveState(MlsGroupSession parent, long now, out int skippedCount)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(parent);
        ObjectDisposedException.ThrowIf(parent.disposed, parent);
        skippedCount = 0;

        if (now < 0 || now > long.MaxValue - PreviousReceiveLifetimeSeconds ||
            GroupContext.Version != ProtocolVersion.Mls10 ||
            parent.GroupContext.Version != ProtocolVersion.Mls10 ||
            GroupContext.CipherSuite != suite.Id ||
            parent.GroupContext.CipherSuite != suite.Id ||
            GroupContext.Epoch == 0 || parent.GroupContext.Epoch != GroupContext.Epoch - 1 ||
            suite.Id != parent.suite.Id || policy != parent.policy ||
            OwnLeafIndex != parent.OwnLeafIndex ||
            OwnLeafIndex >= parent.Tree.LeafCount || OwnLeafIndex >= Tree.LeafCount ||
            !GroupContext.GroupId.AsSpan().SequenceEqual(parent.GroupContext.GroupId) ||
            parent.senderDataSecret.Length != suite.HashSize ||
            !HasValidContextHashLengths(parent.GroupContext) ||
            !CryptographicOperations.FixedTimeEquals(parent.Tree.ComputeTreeHash(suite), parent.GroupContext.TreeHash))
        {
            throw new InvalidDataException("Previous receive state requires consecutive group epochs.");
        }

        if (parent.Tree.GetLeaf((int)OwnLeafIndex) is not { } oldOwnLeaf ||
            Tree.GetLeaf((int)OwnLeafIndex) is null)
            throw new InvalidDataException("Previous receive state requires an active local leaf.");

        var remoteLeaves = new List<(uint Index, byte[] Binding)>();
        int retainedSkipped = 0;
        for (int i = 0; i < parent.Tree.LeafCount; i++)
        {
            if (parent.Tree.GetLeaf(i) is not { } oldLeaf) continue;
            if (i >= Tree.LeafCount || Tree.GetLeaf(i) is not { } currentLeaf ||
                oldLeaf.Credential.Type != currentLeaf.Credential.Type ||
                !oldLeaf.Credential.Identity.AsSpan().SequenceEqual(currentLeaf.Credential.Identity) ||
                !oldLeaf.SignatureKey.AsSpan().SequenceEqual(currentLeaf.SignatureKey))
                return null;

            // An existing leaf only keeps LeafNodeSource.KeyPackage when untouched;
            // a changed KeyPackage leaf in the same slot indicates remove and re-add.
            if (currentLeaf.Source == LeafNodeSource.KeyPackage &&
                !EncodeLeaf(oldLeaf).AsSpan().SequenceEqual(EncodeLeaf(currentLeaf)))
                return null;

            if ((uint)i != OwnLeafIndex)
            {
                retainedSkipped += parent.secretTree.GetChain((uint)i, ContentType.Application).SkippedCount;
                remoteLeaves.Add(((uint)i, ComputeLeafBinding((uint)i, oldLeaf)));
            }
        }

        if (remoteLeaves.Count == 0 ||
            retainedSkipped + secretTree.TotalSkippedKeys > LeafRatchetChain.MaxSkippedKeys)
            return null;

        byte[] successorDigest = SHA384.HashData(GroupContext.Encode());
        byte[] ownBinding = ComputeLeafBinding(OwnLeafIndex, oldOwnLeaf);
        byte[] parentContext = parent.GroupContext.Encode();

        using var writer = new TlsWriter(512);
        writer.WriteUint8(PreviousReceiveFormatVersion);
        writer.WriteUint64((ulong)now);
        writer.WriteBytes(successorDigest);
        writer.WriteBytes(ownBinding);
        writer.WriteVector(parentContext);
        writer.WriteVector(parent.senderDataSecret);
        writer.WriteUint32((uint)remoteLeaves.Count);
        foreach (var (leaf, binding) in remoteLeaves)
        {
            writer.WriteUint32(leaf);
            writer.WriteBytes(binding);
            SecretTree.WriteChain(writer, parent.secretTree.GetChain(leaf, ContentType.Application));
        }

        if (writer.Length > MaxPreviousReceiveStateBytes)
            throw new InvalidDataException("Previous receive state exceeds maximum size.");

        skippedCount = retainedSkipped;
        return writer.ToArray();
    }

    internal void AttachPreviousReceiveState(
        ReadOnlySpan<byte> snapshot,
        long retainedAt,
        long now,
        long? lastSeenAt = null,
        ReadOnlySpan<byte> expectedParentDigest = default,
        int? maxSkippedKeys = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (previousReceiver is not null)
            throw new InvalidOperationException("Previous receive state already loaded.");
        if (snapshot.Length is < 1 or > MaxPreviousReceiveStateBytes)
            throw new InvalidDataException("Previous receive state size is out of bounds.");
        if (retainedAt < 0 || retainedAt > long.MaxValue - PreviousReceiveLifetimeSeconds)
            throw new InvalidDataException("Previous receive state timestamp is invalid.");

        long floor = lastSeenAt ?? retainedAt;
        if (floor < retainedAt || now < floor || now - retainedAt >= PreviousReceiveLifetimeSeconds)
            throw new InvalidDataException("Previous receive state is expired or clock moved backward.");
        if (!expectedParentDigest.IsEmpty && expectedParentDigest.Length != DigestSize)
            throw new InvalidDataException("Invalid expected parent context digest.");
        if (OwnLeafIndex >= Tree.LeafCount || Tree.GetLeaf((int)OwnLeafIndex) is not { } ownLeaf)
            throw new InvalidDataException("Local MLS leaf is unavailable.");

        var reader = new TlsReader(snapshot);
        if (reader.ReadUint8() != PreviousReceiveFormatVersion)
            throw new InvalidDataException("Unsupported previous receive state version.");
        if (reader.ReadUint64() != (ulong)retainedAt)
            throw new InvalidDataException("Previous receive state time mismatch.");

        var successorDigest = reader.ReadOpaque(DigestSize);
        if (!CryptographicOperations.FixedTimeEquals(successorDigest, SHA384.HashData(GroupContext.Encode())))
            throw new InvalidDataException("Previous receive state does not match the active epoch context.");

        var ownBinding = reader.ReadOpaque(DigestSize);
        if (!CryptographicOperations.FixedTimeEquals(ownBinding, ComputeLeafBinding(OwnLeafIndex, ownLeaf)))
            throw new InvalidDataException("Previous receive state local leaf mismatch.");

        var contextBytes = reader.ReadVector(65_536);
        byte[] parentDigest = SHA384.HashData(contextBytes);
        if (!expectedParentDigest.IsEmpty && !CryptographicOperations.FixedTimeEquals(parentDigest, expectedParentDigest))
            throw new InvalidDataException("Previous receive state parent context mismatch.");

        var contextReader = new TlsReader(contextBytes);
        var context = MlsGroupContext.ReadFrom(ref contextReader);
        contextReader.EnsureConsumed();
        if (context.Version != ProtocolVersion.Mls10 || context.CipherSuite != suite.Id ||
            GroupContext.Epoch == 0 || context.Epoch != GroupContext.Epoch - 1 ||
            !context.GroupId.AsSpan().SequenceEqual(GroupContext.GroupId) ||
            !HasValidContextHashLengths(context))
            throw new InvalidDataException("Previous receive state does not belong to this group.");

        var senderData = reader.ReadVector(suite.HashSize);
        if (senderData.Length != suite.HashSize)
            throw new InvalidDataException("Invalid previous sender data secret.");

        uint count = reader.ReadUint32();
        int minLeafBytes = 4 + DigestSize + 1 + suite.HashSize + 8;
        if (count == 0 || count >= Tree.LeafCount || count > reader.Remaining / minLeafBytes)
            throw new InvalidDataException("Invalid previous receiver count.");

        int groupBudget = LeafRatchetChain.MaxSkippedKeys - secretTree.TotalSkippedKeys;
        int budget = maxSkippedKeys is int cap ? Math.Min(groupBudget, cap) : groupBudget;
        if (budget < 0)
            throw new InvalidDataException("Previous receive state exceeds group saved-key budget.");

        var receiver = new PreviousEpochReceiver(
            context,
            contextBytes.ToArray(),
            parentDigest,
            successorDigest.ToArray(),
            ownBinding.ToArray(),
            senderData.ToArray(),
            retainedAt,
            Math.Max(floor, now));
        try
        {
            bool hasPreviousLeaf = false;
            uint previousLeaf = 0;
            for (int i = 0; i < count; i++)
            {
                uint leaf = reader.ReadUint32();
                if ((hasPreviousLeaf && leaf <= previousLeaf) ||
                    leaf == OwnLeafIndex || leaf >= Tree.LeafCount ||
                    Tree.GetLeaf((int)leaf) is not { } currentLeaf)
                    throw new InvalidDataException("Invalid previous receiver leaf.");

                var leafBinding = reader.ReadOpaque(DigestSize);
                if (!CryptographicOperations.FixedTimeEquals(leafBinding, ComputeLeafBinding(leaf, currentLeaf)))
                    throw new InvalidDataException("Previous receiver leaf identity or key changed.");

                var chain = SecretTree.ReadChain(suite, ref reader, ref budget);
                receiver.AddChain(leaf, leafBinding.ToArray(), chain);
                hasPreviousLeaf = true;
                previousLeaf = leaf;
            }
            reader.EnsureConsumed();
            previousReceiver = receiver;
        }
        catch
        {
            receiver.Dispose();
            throw;
        }
    }

    internal void DetachPreviousReceiveState()
    {
        previousReceiver?.Dispose();
        previousReceiver = null;
        PreviousReceiveChanged = false;
    }

    internal byte[] ExportPreviousReceiveState()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var receiver = previousReceiver ?? throw new InvalidOperationException("Previous receive state unavailable.");
        using var writer = new TlsWriter(512);
        writer.WriteUint8(PreviousReceiveFormatVersion);
        writer.WriteUint64((ulong)receiver.RetainedAt);
        writer.WriteBytes(receiver.SuccessorDigest);
        writer.WriteBytes(receiver.OwnBinding);
        writer.WriteVector(receiver.EncodedContext);
        writer.WriteVector(receiver.SenderData);
        writer.WriteUint32((uint)receiver.Chains.Count);
        foreach (var (leaf, entry) in receiver.Chains.OrderBy(kv => kv.Key))
        {
            writer.WriteUint32(leaf);
            writer.WriteBytes(entry.Binding);
            SecretTree.WriteChain(writer, entry.Chain);
        }
        if (writer.Length > MaxPreviousReceiveStateBytes)
            throw new InvalidDataException("Previous receive state exceeds maximum size.");
        return writer.ToArray();
    }

    private bool HasValidContextHashLengths(MlsGroupContext context) =>
        context.TreeHash.Length == suite.HashSize &&
        context.ConfirmedTranscriptHash.Length == (context.Epoch == 0 ? 0 : suite.HashSize);

    private static byte[] ComputeLeafBinding(uint leafIndex, MlsLeafNode leaf)
    {
        using var writer = new TlsWriter(128 + leaf.SignatureKey.Length);
        writer.WriteUint32(leafIndex);
        writer.WriteUint16((ushort)leaf.Credential.Type);
        writer.WriteVector(leaf.Credential.Identity);
        writer.WriteVector(leaf.SignatureKey);
        return SHA384.HashData(writer.WrittenSpan);
    }

    private sealed class PreviousEpochReceiver(
        MlsGroupContext context,
        byte[] encodedContext,
        byte[] parentDigest,
        byte[] successorDigest,
        byte[] ownBinding,
        byte[] senderData,
        long retainedAt,
        long lastSeenAt) : IDisposable
    {
        public MlsGroupContext Context { get; } = context;
        public byte[] EncodedContext { get; } = encodedContext;
        public byte[] ParentDigest { get; } = parentDigest;
        public byte[] SuccessorDigest { get; } = successorDigest;
        public byte[] OwnBinding { get; } = ownBinding;
        public byte[] SenderData { get; } = senderData;
        public long RetainedAt { get; } = retainedAt;
        public long LastSeenAt { get; set; } = lastSeenAt;
        public Dictionary<uint, (byte[] Binding, LeafRatchetChain Chain)> Chains { get; } = new();
        public int SkippedCount => Chains.Values.Sum(entry => entry.Chain.SkippedCount);

        public void AddChain(uint leaf, byte[] binding, LeafRatchetChain chain) =>
            Chains.Add(leaf, (binding, chain));

        public LeafRatchetChain GetChain(uint leaf, MlsLeafNode currentLeaf)
        {
            if (!Chains.TryGetValue(leaf, out var entry) ||
                !CryptographicOperations.FixedTimeEquals(entry.Binding, ComputeLeafBinding(leaf, currentLeaf)))
                throw new InvalidDataException("Sender has no previous receive chain.");
            return entry.Chain;
        }

        public void ReplaceChain(uint leaf, LeafRatchetChain expected, LeafRatchetChain replacement)
        {
            if (!Chains.TryGetValue(leaf, out var entry) || !ReferenceEquals(entry.Chain, expected))
                throw new InvalidOperationException("Previous receive ratchet changed.");
            Chains[leaf] = (entry.Binding, replacement);
            expected.Dispose();
        }

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(SenderData);
            foreach (var (_, chain) in Chains.Values) chain.Dispose();
            Chains.Clear();
        }
    }
}
