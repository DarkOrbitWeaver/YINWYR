using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Mls;

public sealed record TreeNode(MlsLeafNode? Leaf, MlsParentNode? Parent)
{
    public bool IsLeaf => Leaf is not null;
    public bool IsParent => Parent is not null;
    public byte[] EncryptionKey => Leaf?.EncryptionKey ?? Parent!.EncryptionKey;
}

public sealed class RatchetTree
{
    private readonly List<TreeNode?> nodes;

    public RatchetTree(int leafCount = 1)
    {
        int width = TreeMath.NodeCount(TreeMath.PowerOfTwoLeaves(leafCount));
        nodes = new List<TreeNode?>(width);
        for (int i = 0; i < width; i++)
            nodes.Add(null);
    }

    private RatchetTree(List<TreeNode?> nodes)
    {
        this.nodes = nodes;
    }

    public int NodeCount => nodes.Count;
    public int LeafCount => TreeMath.LeafCount(nodes.Count);
    public TreeNode? this[int nodeIndex] => nodes[nodeIndex];

    public MlsLeafNode? GetLeaf(int leafIndex)
    {
        int idx = TreeMath.LeafToNode(leafIndex);
        return idx < nodes.Count ? nodes[idx]?.Leaf : null;
    }

    public MlsParentNode? GetParent(int nodeIndex) =>
        nodeIndex < nodes.Count ? nodes[nodeIndex]?.Parent : null;

    public RatchetTree Clone() => new(new List<TreeNode?>(nodes));

    public void SetLeaf(int leafIndex, MlsLeafNode? leaf)
    {
        EnsureLeafCapacity(leafIndex + 1);
        nodes[TreeMath.LeafToNode(leafIndex)] = leaf is null ? null : new TreeNode(leaf, null);
    }

    public void SetParent(int nodeIndex, MlsParentNode? parent)
    {
        if (TreeMath.IsLeaf(nodeIndex))
            throw new ArgumentException("Cannot store parent at even leaf index.", nameof(nodeIndex));
        nodes[nodeIndex] = parent is null ? null : new TreeNode(null, parent);
    }

    public int AddLeaf(MlsLeafNode leaf)
    {
        int existingLeaves = LeafCount;
        for (int i = 0; i < existingLeaves; i++)
        {
            if (GetLeaf(i) is null)
            {
                SetLeaf(i, leaf);
                AddUnmergedLeafToAncestors(i);
                return i;
            }
        }

        int newLeafIndex = existingLeaves;
        EnsureLeafCapacity(newLeafIndex + 1);
        SetLeaf(newLeafIndex, leaf);
        AddUnmergedLeafToAncestors(newLeafIndex);
        return newLeafIndex;
    }

    public void UpdateLeaf(int leafIndex, MlsLeafNode newLeaf)
    {
        BlankDirectPath(leafIndex);
        SetLeaf(leafIndex, newLeaf);
    }

    public void RemoveLeaf(int leafIndex)
    {
        BlankDirectPath(leafIndex);
        SetLeaf(leafIndex, null);
        TrimRightBlanks();
    }

    private void AddUnmergedLeafToAncestors(int leafIndex)
    {
        foreach (int p in TreeMath.DirectPath(leafIndex, LeafCount))
        {
            var parent = GetParent(p);
            if (parent is not null)
            {
                uint[] updated = [.. parent.UnmergedLeaves, (uint)leafIndex];
                Array.Sort(updated);
                SetParent(p, parent with { UnmergedLeaves = updated });
            }
        }
    }

    private void BlankDirectPath(int leafIndex)
    {
        foreach (int p in TreeMath.DirectPath(leafIndex, LeafCount))
            nodes[p] = null;
    }

    private void EnsureLeafCapacity(int neededLeaves)
    {
        int targetLeaves = TreeMath.PowerOfTwoLeaves(neededLeaves);
        int targetNodes = TreeMath.NodeCount(targetLeaves);
        while (nodes.Count < targetNodes)
            nodes.Add(null);
    }

    private void TrimRightBlanks()
    {
        int lastNonBlankLeaf = -1;
        for (int i = LeafCount - 1; i >= 0; i--)
        {
            if (GetLeaf(i) is not null)
            {
                lastNonBlankLeaf = i;
                break;
            }
        }

        int neededLeaves = Math.Max(1, lastNonBlankLeaf + 1);
        int targetLeaves = TreeMath.PowerOfTwoLeaves(neededLeaves);
        int targetNodes = TreeMath.NodeCount(targetLeaves);
        if (nodes.Count > targetNodes)
            nodes.RemoveRange(targetNodes, nodes.Count - targetNodes);
    }

    public int[] Resolve(int nodeIndex, IReadOnlySet<uint>? excludeLeaves = null)
    {
        var result = new List<int>();
        ResolveInto(nodeIndex, excludeLeaves, result);
        return result.ToArray();
    }

    private void ResolveInto(int nodeIndex, IReadOnlySet<uint>? excludeLeaves, List<int> result)
    {
        if (nodeIndex >= nodes.Count)
            return;

        var node = nodes[nodeIndex];
        if (TreeMath.IsLeaf(nodeIndex))
        {
            if (node?.Leaf is not null)
            {
                uint leafIdx = (uint)TreeMath.NodeToLeaf(nodeIndex);
                if (excludeLeaves is null || !excludeLeaves.Contains(leafIdx))
                    result.Add(nodeIndex);
            }
            return;
        }

        if (node?.Parent is not null)
        {
            result.Add(nodeIndex);
            foreach (uint u in node.Parent.UnmergedLeaves)
            {
                if (excludeLeaves is null || !excludeLeaves.Contains(u))
                    result.Add(TreeMath.LeafToNode((int)u));
            }
            return;
        }

        int left = TreeMath.Left(nodeIndex)!.Value;
        int right = TreeMath.Right(nodeIndex)!.Value;
        ResolveInto(left, excludeLeaves, result);
        ResolveInto(right, excludeLeaves, result);
    }

    // Filtered direct path: parent nodes in DirectPath(leaf) whose corresponding CoPath sibling has a non-empty resolution.
    public (int NodeIndex, int SiblingIndex)[] FilteredDirectPath(int leafIndex)
    {
        int[] direct = TreeMath.DirectPath(leafIndex, LeafCount);
        int[] copath = TreeMath.CoPath(leafIndex, LeafCount);
        var filtered = new List<(int, int)>(direct.Length);
        for (int i = 0; i < direct.Length; i++)
        {
            if (Resolve(copath[i]).Length > 0)
                filtered.Add((direct[i], copath[i]));
        }
        return filtered.ToArray();
    }

    public byte[] ComputeTreeHash(MlsCipherSuite suite) =>
        ComputeNodeHash(suite, TreeMath.Root(LeafCount), excludeLeaves: null);

    public byte[] ComputeNodeHash(MlsCipherSuite suite, int nodeIndex, IReadOnlySet<uint>? excludeLeaves = null)
    {
        using var writer = new TlsWriter(512);
        if (TreeMath.IsLeaf(nodeIndex))
        {
            uint leafIndex = (uint)TreeMath.NodeToLeaf(nodeIndex);
            writer.WriteUint8(1); // NodeType.leaf
            writer.WriteUint32(leafIndex);
            var leaf = (excludeLeaves is not null && excludeLeaves.Contains(leafIndex)) ? null : GetLeaf(checked((int)leafIndex));
            if (leaf is null)
            {
                writer.WriteUint8(0);
            }
            else
            {
                writer.WriteUint8(1);
                leaf.WriteTo(writer);
            }
            return suite.Hash(writer.WrittenSpan);
        }

        var parent = GetParent(nodeIndex);
        writer.WriteUint8(2); // NodeType.parent
        if (parent is null)
        {
            writer.WriteUint8(0);
        }
        else
        {
            MlsParentNode effectiveParent = parent;
            if (excludeLeaves is not null && parent.UnmergedLeaves.Length > 0)
            {
                uint[] filteredUnmerged = parent.UnmergedLeaves.Where(u => !excludeLeaves.Contains(u)).ToArray();
                effectiveParent = parent with { UnmergedLeaves = filteredUnmerged };
            }
            writer.WriteUint8(1);
            effectiveParent.WriteTo(writer);
        }
        byte[] leftHash = ComputeNodeHash(suite, TreeMath.Left(nodeIndex)!.Value, excludeLeaves);
        byte[] rightHash = ComputeNodeHash(suite, TreeMath.Right(nodeIndex)!.Value, excludeLeaves);
        writer.WriteVector(leftHash);
        writer.WriteVector(rightHash);
        return suite.Hash(writer.WrittenSpan);
    }

    public byte[] ComputeParentHash(MlsCipherSuite suite, byte[] encryptionKey, byte[] parentHash, int originalSiblingIndex, uint[] unmergedLeaves)
    {
        HashSet<uint>? excluded = unmergedLeaves.Length == 0 ? null : new HashSet<uint>(unmergedLeaves);
        byte[] siblingHash = ComputeNodeHash(suite, originalSiblingIndex, excluded);
        using var writer = new TlsWriter(256 + encryptionKey.Length);
        writer.WriteVector(encryptionKey);
        writer.WriteVector(parentHash);
        writer.WriteVector(siblingHash);
        return suite.Hash(writer.WrittenSpan);
    }

    public bool ValidateParentHashes(MlsCipherSuite suite)
    {
        for (int p = 1; p < nodes.Count; p += 2)
        {
            var parent = GetParent(p);
            if (parent is null) continue;

            int left = TreeMath.Left(p)!.Value;
            int right = TreeMath.Right(p)!.Value;

            byte[] leftExpectedPh = ComputeParentHash(suite, parent.EncryptionKey, parent.ParentHash, right, parent.UnmergedLeaves);
            byte[] rightExpectedPh = ComputeParentHash(suite, parent.EncryptionKey, parent.ParentHash, left, parent.UnmergedLeaves);

            var excluded = parent.UnmergedLeaves.Length == 0 ? null : new HashSet<uint>(parent.UnmergedLeaves);

            bool leftMatches = ResolutionHasParentHash(left, excluded, leftExpectedPh);
            bool rightMatches = ResolutionHasParentHash(right, excluded, rightExpectedPh);

            if (!leftMatches && !rightMatches)
                return false;
        }
        return true;
    }

    private bool ResolutionHasParentHash(int childIndex, HashSet<uint>? excluded, byte[] expectedParentHash)
    {
        int[] res = Resolve(childIndex, excluded);
        int matchCount = 0;
        foreach (int idx in res)
        {
            var node = nodes[idx];
            if (node is null) continue;
            byte[]? ph = node.Leaf?.ParentHash ?? node.Parent?.ParentHash;
            if (ph is not null && ph.AsSpan().SequenceEqual(expectedParentHash))
                matchCount++;
        }
        return matchCount == 1;
    }

    public bool ValidateTree(
        MlsCipherSuite suite,
        byte[] groupId,
        ulong? nowUnixSeconds = null,
        bool validateLeafSignatures = true)
    {
        var seenEncKeys = new HashSet<string>(StringComparer.Ordinal);
        var seenSigKeys = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node is null) continue;

            if (TreeMath.IsLeaf(i))
            {
                var leaf = node.Leaf!;
                if (leaf.EncryptionKey.Length != suite.Hpke.Npk ||
                    leaf.SignatureKey.Length != suite.SignaturePublicKeySize)
                    return false;

                if (!seenEncKeys.Add(Convert.ToHexString(leaf.EncryptionKey)))
                    return false;
                if (!seenSigKeys.Add(Convert.ToHexString(leaf.SignatureKey)))
                    return false;

                if (leaf.Source == LeafNodeSource.KeyPackage && nowUnixSeconds.HasValue &&
                    leaf.Lifetime is not null && !leaf.Lifetime.IsValidAt(nowUnixSeconds.Value))
                    return false;

                if (!leaf.Capabilities.CipherSuites.Contains((ushort)suite.Id))
                    return false;

                if (validateLeafSignatures && !leaf.VerifySignature(suite, groupId, (uint)TreeMath.NodeToLeaf(i)))
                    return false;
            }
            else
            {
                var parent = node.Parent!;
                if (parent.EncryptionKey.Length != suite.Hpke.Npk)
                    return false;
                if (!seenEncKeys.Add(Convert.ToHexString(parent.EncryptionKey)))
                    return false;

                foreach (uint u in parent.UnmergedLeaves)
                {
                    if ((int)u >= LeafCount || GetLeaf((int)u) is null)
                        return false;
                }
            }
        }

        return ValidateParentHashes(suite);
    }

    public byte[] EncodeRatchetTree()
    {
        int lastNonBlank = -1;
        for (int i = nodes.Count - 1; i >= 0; i--)
        {
            if (nodes[i] is not null)
            {
                lastNonBlank = i;
                break;
            }
        }

        using var inner = new TlsWriter(4096);
        for (int i = 0; i <= lastNonBlank; i++)
        {
            var node = nodes[i];
            if (node is null)
            {
                inner.WriteUint8(0);
                continue;
            }

            inner.WriteUint8(1);
            if (node.Leaf is not null)
            {
                inner.WriteUint8(1);
                node.Leaf.WriteTo(inner);
            }
            else
            {
                inner.WriteUint8(2);
                node.Parent!.WriteTo(inner);
            }
        }

        using var outer = new TlsWriter(4096);
        outer.WriteVector(inner.WrittenSpan);
        return outer.ToArray();
    }

    public static RatchetTree DecodeRatchetTree(ReadOnlySpan<byte> bytes)
    {
        var reader = new TlsReader(bytes);
        var tree = ReadFrom(ref reader);
        reader.EnsureConsumed();
        return tree;
    }

    public static RatchetTree ReadFrom(ref TlsReader reader)
    {
        var span = reader.ReadVector(4_194_304);
        var inner = new TlsReader(span);
        var raw = new List<TreeNode?>();
        while (!inner.IsEmpty)
        {
            byte present = inner.ReadUint8();
            if (present == 0)
            {
                raw.Add(null);
            }
            else if (present == 1)
            {
                byte nodeType = inner.ReadUint8();
                raw.Add(nodeType switch
                {
                    1 => new TreeNode(MlsLeafNode.ReadFrom(ref inner), null),
                    2 => new TreeNode(null, MlsParentNode.ReadFrom(ref inner)),
                    _ => throw new InvalidDataException($"Invalid RatchetTree NodeType: {nodeType}")
                });
            }
            else
            {
                throw new InvalidDataException($"Invalid optional node flag: {present}");
            }
        }

        int minLeaves = Math.Max(1, (raw.Count + 2) / 2);
        int paddedLeaves = TreeMath.PowerOfTwoLeaves(minLeaves);
        int width = TreeMath.NodeCount(paddedLeaves);
        while (raw.Count < width)
            raw.Add(null);

        // Verify odd/even node invariants
        for (int i = 0; i < raw.Count; i++)
        {
            var n = raw[i];
            if (n is null) continue;
            if (TreeMath.IsLeaf(i) && n.Leaf is null)
                throw new InvalidDataException("Parent node at leaf index.");
            if (!TreeMath.IsLeaf(i) && n.Parent is null)
                throw new InvalidDataException("Leaf node at parent index.");
        }

        return new RatchetTree(raw);
    }
}
