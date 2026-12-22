using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Mls;
using Xunit;

namespace Yinwyr.Core.Tests;

// H12 lab slice (not a release gate): two peers built from separate identity
// material, where every value crossing between them is a byte array - the
// KeyPackage, the Welcome, application messages, a commit, and snapshots.
// No session or key package object is ever handed to the other side, unlike
// the in-process harnesses that pass MlsKeyPackage objects directly.
// Snapshots are the same bytes EncryptedVault.SaveMlsGroupSession stores.
public sealed class MlsIndependentPeerLabTests
{
    [Fact]
    public void ExactSuitePeersExchangeMessagesBothWaysFromBytesOnly()
    {
        var suite = MlsCipherSuite.PqHybrid0x0020;
        Assert.Equal(0x0020, (ushort)suite.Id);
        Assert.True(suite.IsProductionCandidate);

        // Peer B makes its identity and KeyPackage on its own side. Only the
        // encoded package crosses; peer A decodes it from bytes alone.
        var (bobSigPriv, bobSigPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        byte[] bobCredential = RandomNumberGenerator.GetBytes(32);
        using var bobPackage = MlsGroupSession.CreateKeyPackage(suite,
            MlsCredential.Basic(bobCredential), bobSigPriv, bobSigPub, 0, ulong.MaxValue);
        CryptographicOperations.ZeroMemory(bobSigPriv);
        byte[] bobPackageBytes = bobPackage.KeyPackage.EncodeMlsMessage();
        var bobPackageOnA = MlsKeyPackage.DecodeMlsMessage(bobPackageBytes);
        Assert.Equal(MlsCipherSuiteId.PqHybrid0x0020, bobPackageOnA.CipherSuite);
        Assert.Equal(bobPackage.Reference, bobPackageOnA.Reference(suite));

        // Peer A creates the group and invites the decoded package. The
        // Welcome crosses as bytes; B joins with only its own package bundle.
        var (aliceSigPriv, aliceSigPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        byte[] aliceCredential = RandomNumberGenerator.GetBytes(32);
        using var aliceStart = MlsGroupSession.CreateNewGroup(suite, RandomNumberGenerator.GetBytes(16),
            MlsCredential.Basic(aliceCredential), aliceSigPriv, aliceSigPub);
        CryptographicOperations.ZeroMemory(aliceSigPriv);
        using var addBob = aliceStart.CreateCommit(
            [new Proposal(ProposalType.Add, AddKeyPackage: bobPackageOnA)], forcePath: true);
        byte[] welcomeBytes = addBob.WelcomeBytes!;
        using var bob = MlsGroupSession.JoinFromWelcome(welcomeBytes, bobPackage);
        var alice = addBob.NextSession;
        AssertConverged(alice, bob);

        // Application messages both ways in the invite epoch.
        Exchange(alice, bob, "from peer A"u8);
        Exchange(bob, alice, "from peer B"u8);

        // A tampered copy fails authentication and must not burn the
        // receive generation: the genuine message still opens after it.
        byte[] genuine = alice.SealApplicationMessage("do not burn"u8);
        byte[] tampered = genuine.ToArray();
        tampered[^1] ^= 0xFF;
        Assert.Throws<AuthenticationTagMismatchException>(() => bob.OpenPrivateMessage(tampered));
        Assert.Equal("do not burn"u8.ToArray(), bob.OpenPrivateMessage(genuine).Content.ApplicationData);

        // Independence check: snapshot both sides to bytes (the vault
        // persistence format), dispose both live sessions, then continue
        // the exchange between the re-imported instances only.
        byte[] aliceSnapshot = alice.ExportSnapshot();
        byte[] bobSnapshot = bob.ExportSnapshot();
        alice.Dispose();
        bob.Dispose();
        using var aliceRestored = MlsGroupSession.ImportSnapshot(aliceSnapshot);
        using var bobRestored = MlsGroupSession.ImportSnapshot(bobSnapshot);
        CryptographicOperations.ZeroMemory(aliceSnapshot);
        CryptographicOperations.ZeroMemory(bobSnapshot);
        Assert.Equal(0x0020, (ushort)aliceRestored.Suite.Id);
        Assert.Equal(0x0020, (ushort)bobRestored.Suite.Id);
        AssertConverged(aliceRestored, bobRestored);
        Exchange(aliceRestored, bobRestored, "A after snapshot"u8);
        Exchange(bobRestored, aliceRestored, "B after snapshot"u8);

        // The joiner advances the epoch. Only its commit bytes cross, and
        // peer A applies them to its restored session.
        ulong epochBefore = aliceRestored.GroupContext.Epoch;
        using var bobAdvance = bobRestored.CreateCommit([], forcePath: true);
        byte[] commitBytes = bobAdvance.CommitPrivateMessageBytes;
        var aliceNext = aliceRestored.ProcessCommit(aliceRestored.OpenPrivateMessage(commitBytes));
        var bobNext = bobAdvance.NextSession;
        Assert.Equal(epochBefore + 1, aliceNext.GroupContext.Epoch);
        AssertConverged(aliceNext, bobNext);

        // Application messages both ways in the new epoch.
        Exchange(aliceNext, bobNext, "A in epoch two"u8);
        Exchange(bobNext, aliceNext, "B in epoch two"u8);

        aliceNext.Dispose();
        bobNext.Dispose();
    }

    private static void Exchange(MlsGroupSession sender, MlsGroupSession receiver, ReadOnlySpan<byte> payload)
    {
        Assert.Equal(MlsCipherSuiteId.PqHybrid0x0020, sender.Suite.Id);
        Assert.Equal(MlsCipherSuiteId.PqHybrid0x0020, receiver.Suite.Id);
        byte[] sealedBytes = sender.SealApplicationMessage(payload);
        var opened = receiver.OpenPrivateMessage(sealedBytes);
        Assert.Equal(ContentType.Application, opened.Content.ContentType);
        Assert.Equal(sender.OwnLeafIndex, opened.Content.Sender.LeafIndex!.Value);
        Assert.Equal(payload.ToArray(), opened.Content.ApplicationData);
    }

    private static void AssertConverged(MlsGroupSession first, MlsGroupSession second)
    {
        Assert.Equal(first.GroupContext.GroupId, second.GroupContext.GroupId);
        Assert.Equal(first.GroupContext.Epoch, second.GroupContext.Epoch);
        Assert.Equal(first.EpochAuthenticator, second.EpochAuthenticator);
        Assert.Equal(first.InterimTranscriptHash, second.InterimTranscriptHash);
    }
}
