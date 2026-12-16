using System.Security.Cryptography;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Mls;

public sealed partial class MlsGroupSession
{
    internal const long PreviousReceiveLifetimeSeconds = 24 * 60 * 60;
    private PreviousEpochReceiver? previousReceiver;
    internal bool PreviousReceiveChanged { get; private set; }
    internal int SavedReceiveKeyCount => secretTree.TotalSkippedKeys + (previousReceiver?.SkippedCount ?? 0);

    // Keep only other members' application ratchets. No local sender chain,
    // handshake chain, signing key, tree private key or epoch derivation secret.
    internal byte[]? CapturePreviousReceiveState(MlsGroupSession parent, long now)
    {
        if (now < 0 || GroupContext.Epoch == 0 || parent.GroupContext.Epoch != GroupContext.Epoch - 1 ||
            suite.Id != parent.suite.Id || policy != parent.policy || OwnLeafIndex != parent.OwnLeafIndex ||
            !GroupContext.GroupId.AsSpan().SequenceEqual(parent.GroupContext.GroupId))
            throw new InvalidDataException("Previous receive state requires consecutive group epochs.");

        var remoteLeaves = new List<uint>();
        for (int i = 0; i < parent.Tree.LeafCount; i++)
        {
            if (parent.Tree.GetLeaf(i) is not { } oldLeaf) continue;
            if (i >= Tree.LeafCount || Tree.GetLeaf(i) is not { } currentLeaf ||
                !oldLeaf.Credential.Identity.AsSpan().SequenceEqual(currentLeaf.Credential.Identity) ||
                !oldLeaf.SignatureKey.AsSpan().SequenceEqual(currentLeaf.SignatureKey))
                return null;
            if (i != OwnLeafIndex) remoteLeaves.Add((uint)i);
        }
        if (remoteLeaves.Count == 0) return null;

        using var writer = new TlsWriter();
        writer.WriteUint64((ulong)now);
        writer.WriteVector(parent.GroupContext.Encode());
        writer.WriteVector(parent.senderDataSecret);
        writer.WriteUint32((uint)remoteLeaves.Count);
        foreach (uint leaf in remoteLeaves)
        {
            writer.WriteUint32(leaf);
            SecretTree.WriteChain(writer, parent.secretTree.GetChain(leaf, ContentType.Application));
        }
        return writer.ToArray();
    }

    internal void AttachPreviousReceiveState(ReadOnlySpan<byte> snapshot, long retainedAt, long now)
    {
        if (previousReceiver is not null) throw new InvalidOperationException("Previous receive state already loaded.");
        if (retainedAt < 0 || now < retainedAt || now - retainedAt >= PreviousReceiveLifetimeSeconds)
            throw new InvalidDataException("Previous receive state is expired.");

        var reader = new TlsReader(snapshot);
        if (reader.ReadUint64() != (ulong)retainedAt)
            throw new InvalidDataException("Previous receive state time mismatch.");
        var contextReader = new TlsReader(reader.ReadVector(65_536));
        var context = MlsGroupContext.ReadFrom(ref contextReader);
        contextReader.EnsureConsumed();
        if (context.Version != ProtocolVersion.Mls10 || context.CipherSuite != suite.Id ||
            GroupContext.Epoch == 0 || context.Epoch != GroupContext.Epoch - 1 ||
            !context.GroupId.AsSpan().SequenceEqual(GroupContext.GroupId))
            throw new InvalidDataException("Previous receive state does not belong to this group.");
        var senderData = reader.ReadVector(suite.HashSize);
        if (senderData.Length != suite.HashSize)
            throw new InvalidDataException("Invalid previous sender data secret.");

        uint count = reader.ReadUint32();
        if (count == 0 || count >= Tree.LeafCount || count > reader.Remaining / (suite.HashSize + 13))
            throw new InvalidDataException("Invalid previous receiver count.");

        var receiver = new PreviousEpochReceiver(context, senderData.ToArray(), retainedAt);
        try
        {
            int budget = LeafRatchetChain.MaxSkippedKeys - secretTree.TotalSkippedKeys;
            for (int i = 0; i < count; i++)
            {
                uint leaf = reader.ReadUint32();
                if (leaf == OwnLeafIndex || leaf >= Tree.LeafCount || Tree.GetLeaf((int)leaf) is null ||
                    receiver.Chains.ContainsKey(leaf))
                    throw new InvalidDataException("Invalid previous receiver leaf.");
                receiver.Chains.Add(leaf, SecretTree.ReadChain(suite, ref reader, ref budget));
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

    internal byte[] ExportPreviousReceiveState()
    {
        var receiver = previousReceiver ?? throw new InvalidOperationException("Previous receive state unavailable.");
        using var writer = new TlsWriter();
        writer.WriteUint64((ulong)receiver.RetainedAt);
        writer.WriteVector(receiver.Context.Encode());
        writer.WriteVector(receiver.SenderData);
        writer.WriteUint32((uint)receiver.Chains.Count);
        foreach (var (leaf, chain) in receiver.Chains)
        {
            writer.WriteUint32(leaf);
            SecretTree.WriteChain(writer, chain);
        }
        return writer.ToArray();
    }

    internal long PreviousReceiveRetainedAt => previousReceiver?.RetainedAt
        ?? throw new InvalidOperationException("Previous receive state unavailable.");

    private sealed class PreviousEpochReceiver(MlsGroupContext context, byte[] senderData, long retainedAt) : IDisposable
    {
        public MlsGroupContext Context { get; } = context;
        public byte[] SenderData { get; } = senderData;
        public long RetainedAt { get; } = retainedAt;
        public Dictionary<uint, LeafRatchetChain> Chains { get; } = new();
        public int SkippedCount => Chains.Values.Sum(chain => chain.SkippedCount);

        public LeafRatchetChain GetChain(uint leaf) => Chains.TryGetValue(leaf, out var chain)
            ? chain : throw new InvalidDataException("Sender has no previous receive chain.");

        public void ReplaceChain(uint leaf, LeafRatchetChain expected, LeafRatchetChain replacement)
        {
            if (!ReferenceEquals(GetChain(leaf), expected))
                throw new InvalidOperationException("Previous receive ratchet changed.");
            Chains[leaf] = replacement;
            expected.Dispose();
        }

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(SenderData);
            foreach (var chain in Chains.Values) chain.Dispose();
            Chains.Clear();
        }
    }
}
