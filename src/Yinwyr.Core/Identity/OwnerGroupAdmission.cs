using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Mls;

namespace Yinwyr.Core.Identity;

internal sealed record OwnerWelcome(byte[] Welcome,ulong Epoch,byte[] ContextDigest)
{
    internal bool Matches(MlsGroupSession group)=>Epoch==group.GroupContext.Epoch &&
        ContextDigest.AsSpan().SequenceEqual(SHA384.HashData(group.GroupContext.Encode()));
}
internal static class OwnerGroupAdmission
{
    internal const int MaxRecordBytes = 128 * 1024;
    private static ReadOnlySpan<byte> Domain => "YINWYR-OWNER-WELCOME-V2"u8;

    internal static byte[] GroupId(ControlChainState chain)
    {
        using var w = new TlsWriter();
        w.WriteBytes("yinwyr-owner-group-v1"u8);
        w.WriteBytes(chain.AccountId);
        w.WriteUint64(chain.RecoveryGeneration);
        return SHA256.HashData(w.WrittenSpan);
    }

    internal static bool MatchesRoster(MlsGroupSession session, ControlChainState chain, byte[] ownDevice)
    {
        if (!session.GroupContext.GroupId.AsSpan().SequenceEqual(GroupId(chain)) ||
            session.Tree.GetLeaf(checked((int)session.OwnLeafIndex)) is not { } own ||
            !own.Credential.Identity.AsSpan().SequenceEqual(ownDevice))
            return false;
        var actual = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < session.Tree.LeafCount; i++)
        {
            var leaf = session.Tree.GetLeaf(i);
            if (leaf is null) continue;
            if (!chain.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity) ||
                !actual.Add(Convert.ToHexString(leaf.Credential.Identity)))
                return false;
        }
        return actual.SetEquals(chain.ActiveDevices.Select(d => Convert.ToHexString(d.DeviceId)));
    }

    internal static byte[] Sign(ControlChainState chain, byte[] admission, byte[] target,
        byte[] packageReference, byte[] welcome, byte[] adminSeed, MlsGroupSession next)
    {
        if (admission.Length != 48 || target.Length != 16 || packageReference.Length != 48 ||
            welcome.Length is < 1 or > 120_000 || next.GroupContext.Epoch==0 ||
            !next.GroupContext.GroupId.AsSpan().SequenceEqual(GroupId(chain)))
            throw new InvalidDataException("Invalid owner-group admission.");
        using var w = new TlsWriter();
        w.WriteBytes(Domain);
        w.WriteBytes(chain.AccountId);
        w.WriteBytes(chain.HeadDigest);
        w.WriteBytes(GroupId(chain));
        w.WriteBytes(admission);
        w.WriteBytes(target);
        w.WriteBytes(packageReference);
        w.WriteUint64(next.GroupContext.Epoch);
        w.WriteBytes(SHA384.HashData(next.GroupContext.Encode()));
        w.WriteVector(welcome);
        w.WriteVector(SignaturePrimitives.Sign(SignatureAlgorithmKind.MlDsa44, adminSeed, w.WrittenSpan));
        return w.ToArray();
    }

    internal static OwnerWelcome Verify(byte[] record, ControlChainState chain, byte[] admission,
        byte[] target, byte[]? packageReference)
    {
        if (record.Length > MaxRecordBytes || chain.IsRetired || chain.IsFrozenEquivocation ||
            chain.ActiveDevices.Count is < 2 or > 3 || admission.Length != 48 || target.Length != 16 ||
            (packageReference is not null && packageReference.Length != 48) || !chain.ActiveDevices.Any(d => d.DeviceId.AsSpan().SequenceEqual(target)))
            throw new CryptographicException("Invalid current owner-group authority.");
        var r = new TlsReader(record);
        if (!r.ReadOpaque(Domain.Length).SequenceEqual(Domain) ||
            !r.ReadOpaque(32).SequenceEqual(chain.AccountId) ||
            !r.ReadOpaque(48).SequenceEqual(chain.HeadDigest) ||
            !r.ReadOpaque(32).SequenceEqual(GroupId(chain)) ||
            !r.ReadOpaque(48).SequenceEqual(admission) ||
            !r.ReadOpaque(16).SequenceEqual(target))
            throw new CryptographicException("Owner-group admission binding mismatch.");
        var reference=r.ReadOpaque(48);
        if(packageReference is not null && !reference.SequenceEqual(packageReference))
            throw new CryptographicException("Owner-group package binding mismatch.");
        ulong epoch=r.ReadUint64();
        byte[] digest=r.ReadOpaque(48).ToArray();
        byte[] welcome = r.ReadVector(120_000).ToArray();
        int signedLength = record.Length - r.Remaining;
        byte[] signature = r.ReadVector(SignaturePrimitives.MlDsa44SignatureSize).ToArray();
        r.EnsureConsumed();
        if (epoch==0 || welcome.Length == 0 || !SignaturePrimitives.Verify(SignatureAlgorithmKind.MlDsa44,
            chain.AdminPublicKey, record.AsSpan(0, signedLength), signature))
            throw new CryptographicException("Owner-group administrator signature rejected.");
        return new OwnerWelcome(welcome,epoch,digest);
    }
}
