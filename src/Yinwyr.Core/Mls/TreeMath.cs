namespace Yinwyr.Core.Mls;

// RFC 9420 Appendix C left-balanced binary tree math using explicit bounded branches.
public static class TreeMath
{
    public static int NodeCount(int leafCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(leafCount, 1);
        return checked(2 * leafCount - 1);
    }

    public static int LeafCount(int nodeCount)
    {
        if (nodeCount < 1 || (nodeCount & 1) == 0)
            throw new ArgumentOutOfRangeException(nameof(nodeCount), "Node count must be a positive odd integer.");
        return (nodeCount + 1) / 2;
    }

    public static int Root(int leafCount)
    {
        int width = NodeCount(leafCount);
        int k = 0;
        int power = 1;
        while (power <= width)
        {
            power <<= 1;
            k++;
        }
        return (1 << (k - 1)) - 1;
    }

    public static int Level(int nodeIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(nodeIndex);
        int level = 0;
        for (int bits = nodeIndex; (bits & 1) != 0; bits >>= 1)
            level++;
        return level;
    }

    public static bool IsLeaf(int nodeIndex) => (nodeIndex & 1) == 0;
    public static int LeafToNode(int leafIndex) => checked(leafIndex * 2);

    public static int NodeToLeaf(int nodeIndex) =>
        IsLeaf(nodeIndex) ? nodeIndex / 2 : throw new ArgumentException("Not a leaf node.", nameof(nodeIndex));

    public static int? Left(int nodeIndex)
    {
        int k = Level(nodeIndex);
        if (k == 0) return null;
        return nodeIndex ^ (1 << (k - 1));
    }

    public static int? Right(int nodeIndex)
    {
        int k = Level(nodeIndex);
        if (k == 0) return null;
        return nodeIndex ^ (3 << (k - 1));
    }

    public static int? Parent(int nodeIndex, int leafCount)
    {
        int root = Root(leafCount);
        if (nodeIndex == root) return null;
        int k = Level(nodeIndex);
        int p = (nodeIndex | (1 << k)) & ~(1 << (k + 1));
        int width = NodeCount(leafCount);
        while (p >= width)
        {
            k = Level(p);
            p = (p | (1 << k)) & ~(1 << (k + 1));
        }
        return p;
    }

    public static int? Sibling(int nodeIndex, int leafCount)
    {
        int? parent = Parent(nodeIndex, leafCount);
        if (parent is null) return null;
        int left = Left(parent.Value)!.Value;
        int right = Right(parent.Value)!.Value;
        return nodeIndex == left ? right : left;
    }

    public static int[] DirectPath(int leafIndex, int leafCount)
    {
        int node = LeafToNode(leafIndex);
        var path = new List<int>();
        while (true)
        {
            int? parent = Parent(node, leafCount);
            if (parent is null) break;
            path.Add(parent.Value);
            node = parent.Value;
        }
        return path.ToArray();
    }

    public static int[] CoPath(int leafIndex, int leafCount)
    {
        int node = LeafToNode(leafIndex);
        var copath = new List<int>();
        while (true)
        {
            int? parent = Parent(node, leafCount);
            if (parent is null) break;
            int sibling = Sibling(node, leafCount)!.Value;
            copath.Add(sibling);
            node = parent.Value;
        }
        return copath.ToArray();
    }

    public static int CommonAncestor(int x, int y)
    {
        int lx = Level(x) + 1;
        int ly = Level(y) + 1;
        if (lx <= ly && (x >> ly) == (y >> ly)) return y;
        if (ly <= lx && (x >> lx) == (y >> lx)) return x;

        int xn = x;
        int yn = y;
        int k = 0;
        while (xn != yn)
        {
            xn >>= 1;
            yn >>= 1;
            k++;
        }
        return (xn << k) | ((1 << (k - 1)) - 1);
    }

    public static int PowerOfTwoLeaves(int populatedLeafCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(populatedLeafCount, 1);
        int n = 1;
        while (n < populatedLeafCount)
            n <<= 1;
        return n;
    }
}
