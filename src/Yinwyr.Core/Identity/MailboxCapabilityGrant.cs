using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Identity;

public sealed record MailboxCapabilityGrant(byte[] IssuerAccountId,byte[] IssuerDeviceId,byte[] PeerAccountId,
    byte[] CapabilityId,ulong Generation,ulong RecoveryGeneration,byte[] Capability,ulong PeerRecoveryGeneration=1)
{
    private static ReadOnlySpan<byte> Domain=>"YINWYR-MAILBOX-GRANT-V2"u8;

    public static byte[] Sign(byte[] signingSeed,MailboxCapabilityGrant grant)
    {
        using var writer=new TlsWriter(512);
        writer.WriteBytes(Domain);
        writer.WriteBytes(Require(grant.IssuerAccountId,32));
        writer.WriteBytes(Require(grant.IssuerDeviceId,16));
        writer.WriteBytes(Require(grant.PeerAccountId,32));
        writer.WriteBytes(Require(grant.CapabilityId,16));
        if(grant.Generation==0 || grant.RecoveryGeneration==0 || grant.PeerRecoveryGeneration==0) throw new InvalidDataException("Invalid grant generation.");
        writer.WriteUint64(grant.Generation);
        writer.WriteUint64(grant.RecoveryGeneration);
        writer.WriteUint64(grant.PeerRecoveryGeneration);
        writer.WriteBytes(Require(grant.Capability,32));
        byte[] signature=SignaturePrimitives.Sign(SignatureAlgorithmKind.MlDsa44,signingSeed,writer.WrittenSpan);
        writer.WriteVector(signature);
        return writer.ToArray();
    }

    public static MailboxCapabilityGrant Verify(ReadOnlySpan<byte> encoded,ControlChainState issuer,
        ReadOnlySpan<byte> expectedPeer,ulong expectedPeerGeneration=1)
    {
        if(encoded.Length>4096 || issuer.IsRetired || issuer.IsFrozenEquivocation)
            throw new InvalidDataException("Invalid mailbox grant.");
        var r=new TlsReader(encoded);
        if(!r.ReadOpaque(Domain.Length).SequenceEqual(Domain)) throw new InvalidDataException("Invalid mailbox grant domain.");
        byte[] account=r.ReadOpaque(32).ToArray(),device=r.ReadOpaque(16).ToArray(),peer=r.ReadOpaque(32).ToArray();
        byte[] slot=r.ReadOpaque(16).ToArray();
        ulong generation=r.ReadUint64(),recoveryGeneration=r.ReadUint64(),peerGeneration=r.ReadUint64();
        byte[] capability=r.ReadOpaque(32).ToArray();
        try
        {
            int signedLength=encoded.Length-r.Remaining;
            byte[] signature=r.ReadVector(SignaturePrimitives.MlDsa44SignatureSize).ToArray();
            r.EnsureConsumed();
            var member=issuer.ActiveDevices.SingleOrDefault(d=>d.DeviceId.AsSpan().SequenceEqual(device));
            if(!account.AsSpan().SequenceEqual(issuer.AccountId) || !peer.AsSpan().SequenceEqual(expectedPeer) ||
                account.AsSpan().SequenceEqual(peer) || generation==0 || generation>long.MaxValue ||
                recoveryGeneration!=issuer.RecoveryGeneration || peerGeneration!=expectedPeerGeneration || member is null || capability.All(b=>b==0) ||
                !SignaturePrimitives.Verify(SignatureAlgorithmKind.MlDsa44,member.MlsSigningMlDsa44PublicKey,encoded[..signedLength],signature))
                throw new CryptographicException("Mailbox grant is not authorized for this contact.");
            return new MailboxCapabilityGrant(account,device,peer,slot,generation,recoveryGeneration,capability,peerGeneration);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(capability);
            throw;
        }
    }

    private static byte[] Require(byte[] value,int length)=>value.Length==length?value:
        throw new InvalidDataException("Invalid mailbox grant field length.");
}
