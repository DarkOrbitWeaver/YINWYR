using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Mls;
using Xunit;

namespace Yinwyr.Core.Tests;

// A KeyPackage's lifetime limits when it can be used to add someone. It says nothing about how long they stay.
public sealed class MlsMemberLifetimeTests
{
    private const ulong Added = 1_800_000_000, Later = Added + 90 * 24 * 3600;
    private static readonly MlsCipherSuite Suite = MlsCipherSuite.PqHybrid0x0020;

    [Fact]
    public void AMemberWhoNeverCommittedDoesNotBlockLaterChanges()
    {
        var (aliceSeed, alicePublic) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        using var group = MlsGroupSession.CreateNewGroup(Suite, RandomNumberGenerator.GetBytes(32), MlsCredential.Basic([1]), aliceSeed, alicePublic);
        using var bobPackage = Package(2, Added + 86400);
        using var addBob = group.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: bobPackage.KeyPackage)], forcePath: true, nowUnixSeconds: Added);
        using var bob = MlsGroupSession.JoinFromWelcome(addBob.WelcomeBytes!, bobPackage, nowUnixSeconds: Added);

        using var carolPackage = Package(3, Later + 86400);
        using var addCarol = addBob.NextSession.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: carolPackage.KeyPackage)], forcePath: true, nowUnixSeconds: Later);
        using var bobNext = bob.ProcessCommit(bob.OpenPrivateMessage(addCarol.CommitPrivateMessageBytes), nowUnixSeconds: Later);
        using var carol = MlsGroupSession.JoinFromWelcome(addCarol.WelcomeBytes!, carolPackage, nowUnixSeconds: Later);

        Assert.Equal(addCarol.NextSession.GroupContext.Encode(), bobNext.GroupContext.Encode());
        Assert.Equal(addCarol.NextSession.GroupContext.Encode(), carol.GroupContext.Encode());
    }

    [Fact]
    public void AnExpiredPackageStillCannotAddOrJoin()
    {
        var (seed, publicKey) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        using var group = MlsGroupSession.CreateNewGroup(Suite, RandomNumberGenerator.GetBytes(32), MlsCredential.Basic([1]), seed, publicKey);
        using var package = Package(2, Added + 86400);
        Assert.Throws<InvalidDataException>(() =>
            group.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: package.KeyPackage)], forcePath: true, nowUnixSeconds: Later));
        using var add = group.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: package.KeyPackage)], forcePath: true, nowUnixSeconds: Added);
        Assert.Throws<InvalidDataException>(() => MlsGroupSession.JoinFromWelcome(add.WelcomeBytes!, package, nowUnixSeconds: Later));
    }

    private static MlsKeyPackageBundle Package(byte id, ulong expires)
    {
        var (seed, publicKey) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        return MlsGroupSession.CreateKeyPackage(Suite, MlsCredential.Basic([id]), seed, publicKey, Added - 60, expires);
    }
}
