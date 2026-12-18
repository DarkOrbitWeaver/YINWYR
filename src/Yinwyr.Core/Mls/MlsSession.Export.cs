using Yinwyr.Core.Crypto;
using System.Security.Cryptography;

namespace Yinwyr.Core.Mls;

public sealed partial class MlsGroupSession
{
    // RFC 9420 section 8.5 MLS-Exporter. The caller supplies context that binds
    // the output to its exact use; labels must stay distinct from other purposes.
    internal byte[] ExportSecret(string label, ReadOnlySpan<byte> context, int length)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return ExportSecret(suite, exporterSecret, label, context, length);
    }

    internal bool TryFindLeafForDevice(ReadOnlySpan<byte> deviceId, out uint leafIndex)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        for (int i = 0; i < Tree.LeafCount; i++)
        {
            MlsLeafNode? leaf = Tree.GetLeaf(i);
            if (leaf is not null && leaf.Credential.Identity.AsSpan().SequenceEqual(deviceId))
            {
                leafIndex = (uint)i;
                return true;
            }
        }
        leafIndex = 0;
        return false;
    }
    internal static byte[] ExportSecret(MlsCipherSuite suite, ReadOnlySpan<byte> exporterSecret,
        string label, ReadOnlySpan<byte> context, int length)
    {
        ArgumentNullException.ThrowIfNull(label);
        if (label.Length is 0 or > 255 || label.Contains('\0'))
            throw new ArgumentException("MLS exporter label is invalid.", nameof(label));
        if (length is < 1 or > 65_536)
            throw new ArgumentOutOfRangeException(nameof(length));

        byte[] labeledSecret = suite.ExpandWithLabel(exporterSecret, label, [], suite.HashSize);
        try
        {
            return suite.ExpandWithLabel(labeledSecret, "exported", suite.Hash(context), length);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(labeledSecret);
        }
    }
}
