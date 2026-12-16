using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Mls;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class MlsPreviousEpochTests
{
    [Fact]
    public void DelayedApplicationReceiveIsSeparateFromActiveStateAndSurvivesReopen()
    {
        const long now = 1_800_000_000;
        var suite = MlsCipherSuite.PqHybrid0x0020;
        var (aliceKey, alicePub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (bobKey, bobPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        using var alice = MlsGroupSession.CreateNewGroup(suite, RandomNumberGenerator.GetBytes(16),
            MlsCredential.Basic("alice"u8.ToArray()), aliceKey, alicePub);
        using var package = MlsGroupSession.CreateKeyPackage(suite, MlsCredential.Basic("bob"u8.ToArray()),
            bobKey, bobPub, 0, ulong.MaxValue);
        using var add = alice.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: package.KeyPackage)]);
        using var bob = MlsGroupSession.JoinFromWelcome(add.WelcomeBytes!, package);
        var sender = add.NextSession;
        byte[] first = sender.SealApplicationMessage("first"u8);
        byte[] second = sender.SealApplicationMessage("second"u8);
        byte[] own = bob.SealApplicationMessage("own"u8);
        using var proposalSender = MlsGroupSession.ImportSnapshot(sender.ExportSnapshot());
        byte[] proposal = proposalSender.SealProposalMessage(new Proposal(ProposalType.Remove, RemoveLeaf: bob.OwnLeafIndex));
        using var update = sender.CreateCommit([]);
        using var next = bob.ProcessCommit(bob.OpenPrivateMessage(update.CommitPrivateMessageBytes));
        byte[] retained = next.CapturePreviousReceiveState(bob, now)!;
        Assert.NotNull(retained);
        byte[] active = next.ExportSnapshot();
        next.AttachPreviousReceiveState(retained, now, now);
        Assert.Throws<InvalidDataException>(() => next.OpenPrivateMessage(second));
        Assert.Throws<InvalidDataException>(() => next.OpenPrivateMessageForReceive(own, now));
        Assert.Throws<InvalidDataException>(() => next.OpenPrivateMessageForReceive(proposal, now));
        Assert.Throws<InvalidDataException>(() => next.OpenPrivateMessageForReceive(second, now + 86400));
        Assert.Throws<InvalidDataException>(() => next.OpenPrivateMessageForReceive(second, now - 1));
        byte[] corrupted = second.ToArray();
        corrupted[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => next.OpenPrivateMessageForReceive(corrupted, now));
        Assert.Equal(retained, next.ExportPreviousReceiveState());
        Assert.Equal("second"u8.ToArray(), next.OpenPrivateMessageForReceive(second, now).Content.ApplicationData);
        Assert.Equal(active, next.ExportSnapshot());
        Assert.True(next.PreviousReceiveChanged);
        using var reopened = MlsGroupSession.ImportSnapshot(active);
        reopened.AttachPreviousReceiveState(next.ExportPreviousReceiveState(), now, now + 1);
        Assert.Throws<CryptographicException>(() => reopened.OpenPrivateMessageForReceive(second, now + 1));
        Assert.Equal("first"u8.ToArray(), reopened.OpenPrivateMessageForReceive(first, now + 1).Content.ApplicationData);
        byte[] fresh = update.NextSession.SealApplicationMessage("fresh"u8);
        Assert.Equal("fresh"u8.ToArray(), reopened.OpenPrivateMessageForReceive(fresh, now + 1).Content.ApplicationData);
        using var receiptPeer = MlsGroupSession.ImportSnapshot(update.NextSession.ExportSnapshot());
        byte[] receipt = reopened.SealApplicationMessage("receipt"u8);
        Assert.Equal("receipt"u8.ToArray(), receiptPeer.OpenPrivateMessage(receipt).Content.ApplicationData);
    }

    [Fact]
    public void RemovingAMemberPreventsRetainingTheParentReceiveState()
    {
        const long now = 1_800_000_000;
        var suite = MlsCipherSuite.PqHybrid0x0020;
        var (aliceKey, alicePub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (bobKey, bobPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (carolKey, carolPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        using var alice = MlsGroupSession.CreateNewGroup(suite, RandomNumberGenerator.GetBytes(16),
            MlsCredential.Basic("alice"u8.ToArray()), aliceKey, alicePub);
        using var bobPackage = MlsGroupSession.CreateKeyPackage(suite, MlsCredential.Basic("bob"u8.ToArray()),
            bobKey, bobPub, 0, ulong.MaxValue);
        using var carolPackage = MlsGroupSession.CreateKeyPackage(suite, MlsCredential.Basic("carol"u8.ToArray()),
            carolKey, carolPub, 0, ulong.MaxValue);
        using var add = alice.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: bobPackage.KeyPackage),
            new Proposal(ProposalType.Add, AddKeyPackage: carolPackage.KeyPackage)]);
        using var bob = MlsGroupSession.JoinFromWelcome(add.WelcomeBytes!, bobPackage);
        using var carol = MlsGroupSession.JoinFromWelcome(add.WelcomeBytes!, carolPackage);
        byte[] delayed = add.NextSession.SealApplicationMessage("delayed"u8);
        using var remove = add.NextSession.CreateCommit([new Proposal(ProposalType.Remove, RemoveLeaf: carol.OwnLeafIndex)]);
        using var next = bob.ProcessCommit(bob.OpenPrivateMessage(remove.CommitPrivateMessageBytes));
        Assert.Null(next.CapturePreviousReceiveState(bob, now));
        Assert.Throws<InvalidDataException>(() => next.OpenPrivateMessageForReceive(delayed, now));
    }
}
