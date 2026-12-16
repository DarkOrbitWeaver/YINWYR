using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Identity;

// A sibling receives write authority for one installation, not an account-wide
// capability and not a key for message content.
internal sealed record SiblingMailboxGrant(byte[] Issuer,byte[] Source,byte[] Id,ulong Generation,byte[] Secret):IDisposable
{
    private static ReadOnlySpan<byte> Domain=>"YINWYR-SIBLING-GRANT-V1"u8;
    public void Dispose()=>CryptographicOperations.ZeroMemory(Secret);

    internal byte[] Sign(ControlChainState chain,byte[] seed)
    {
        if(Issuer.Length!=16||Source.Length!=16||Id.Length!=16||Secret.Length!=32||
            Generation==0||Generation>long.MaxValue||Issuer.AsSpan().SequenceEqual(Source))
            throw new InvalidDataException("Invalid sibling grant fields.");
        using var w=new TlsWriter();
        w.WriteBytes(Domain);
        w.WriteBytes(chain.AccountId);
        w.WriteUint64(chain.RecoveryGeneration);
        w.WriteBytes(Issuer);
        w.WriteBytes(Source);
        w.WriteBytes(Id);
        w.WriteUint64(Generation);
        w.WriteBytes(Secret);
        w.WriteVector(SignaturePrimitives.Sign(SignatureAlgorithmKind.MlDsa44,seed,w.WrittenSpan));
        return w.ToArray();
    }

    internal static SiblingMailboxGrant Verify(byte[] record,ControlChainState chain,byte[] expectedSource)
    {
        if(record.Length>4096 || chain.IsRetired||chain.IsFrozenEquivocation)
            throw new InvalidDataException("Invalid sibling grant.");
        var r=new TlsReader(record);
        if(!r.ReadOpaque(Domain.Length).SequenceEqual(Domain) ||
            !r.ReadOpaque(32).SequenceEqual(chain.AccountId)||r.ReadUint64()!=chain.RecoveryGeneration)
            throw new CryptographicException("Sibling grant identity generation mismatch.");
        byte[] issuer=r.ReadOpaque(16).ToArray(),source=r.ReadOpaque(16).ToArray(),id=r.ReadOpaque(16).ToArray();
        ulong generation=r.ReadUint64();
        byte[] secret=r.ReadOpaque(32).ToArray();
        try
        {
            int length=record.Length-r.Remaining;
            byte[] signature=r.ReadVector(SignaturePrimitives.MlDsa44SignatureSize).ToArray();
            r.EnsureConsumed();
            var device=chain.ActiveDevices.SingleOrDefault(d=>d.DeviceId.AsSpan().SequenceEqual(issuer));
            if(device is null||!source.AsSpan().SequenceEqual(expectedSource)||
                issuer.AsSpan().SequenceEqual(source)||!chain.ActiveDevices.Any(d=>d.DeviceId.AsSpan().SequenceEqual(source))||
                generation==0||generation>long.MaxValue||secret.All(b=>b==0)||
                !SignaturePrimitives.Verify(SignatureAlgorithmKind.MlDsa44,device.MlsSigningMlDsa44PublicKey,record.AsSpan(0,length),signature))
                throw new CryptographicException("Sibling grant signature or source rejected.");
            return new SiblingMailboxGrant(issuer,source,id,generation,secret);
        }
        catch{CryptographicOperations.ZeroMemory(secret);throw;}
    }
}
