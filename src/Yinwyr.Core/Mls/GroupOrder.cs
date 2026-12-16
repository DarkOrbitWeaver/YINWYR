using System.Security.Cryptography;

namespace Yinwyr.Core.Mls;

internal sealed record GroupOrderSlot(byte[] Id, byte[] Capability, byte[] ParentDigest) : IDisposable
{
    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(Id);
        CryptographicOperations.ZeroMemory(Capability);
    }
}

internal sealed record OrderedCommit(byte[] RequestId, byte[] Digest, byte[] Bytes)
{
    internal const int MaxBytes=128*1024;

    internal static OrderedCommit Create(byte[] bytes)
    {
        if(bytes.Length is <1 or >MaxBytes)throw new InvalidDataException("Commit exceeds ordering bounds.");
        return new OrderedCommit(RandomNumberGenerator.GetBytes(16),SHA384.HashData(bytes),bytes);
    }

    internal bool Matches(OrderedCommit other)=>RequestId.AsSpan().SequenceEqual(other.RequestId) &&
        Digest.AsSpan().SequenceEqual(other.Digest) && Bytes.AsSpan().SequenceEqual(other.Bytes);
}

public sealed partial class MlsGroupSession
{
    // A different opaque slot and member capability for every parent epoch.
    // MLS exporter labels are distinct from content and history key purposes.
    internal GroupOrderSlot DeriveOrderSlot()
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        byte[] parent=SHA384.HashData(GroupContext.Encode());
        return new GroupOrderSlot(ExportOrderSecret("yinwyr-order-slot-v1",parent),
            ExportOrderSecret("yinwyr-order-capability-v1",parent),parent);
    }

    private byte[] ExportOrderSecret(string label,byte[] context)
    {
        byte[] derived=suite.ExpandWithLabel(exporterSecret,label,[],suite.HashSize);
        try{return suite.ExpandWithLabel(derived,"exported",suite.Hash(context),32);}
        finally{CryptographicOperations.ZeroMemory(derived);}
    }

    internal bool HasPendingProposals=>pendingProposals.Count!=0;
}
