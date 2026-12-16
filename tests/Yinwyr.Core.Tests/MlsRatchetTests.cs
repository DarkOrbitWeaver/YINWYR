using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Mls;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class MlsRatchetTests
{
    [Fact]
    public void RatchetBoundsPreserveStateAndAllowMissingKeysToBeConsumed()
    {
        var suite = MlsCipherSuite.PqHybrid0x0020;
        using var chain = new LeafRatchetChain(suite, RandomNumberGenerator.GetBytes(suite.HashSize));
        Assert.Throws<CryptographicException>(() => chain.ConsumeReceiverKey(129));
        Assert.Equal(0u, chain.NextGeneration);
        for (uint generation = 128; generation <= 515; generation += 129)
            chain.ConsumeReceiverKey(generation);
        Assert.Equal(512, chain.SkippedCount);
        Assert.Equal(516u, chain.NextGeneration);
        Assert.Throws<CryptographicException>(() => chain.ConsumeReceiverKey(517));
        Assert.Equal(516u, chain.NextGeneration);
        chain.ConsumeReceiverKey(0);
        chain.ConsumeReceiverKey(517);
        Assert.Equal(512, chain.SkippedCount);
        Assert.Throws<CryptographicException>(() => chain.ConsumeReceiverKey(0));
    }

    [Fact]
    public void GenerationExhaustionCannotWrap()
    {
        var suite = MlsCipherSuite.PqHybrid0x0020;
        using var chain = new LeafRatchetChain(suite, RandomNumberGenerator.GetBytes(suite.HashSize), uint.MaxValue - 1);
        Assert.Throws<CryptographicException>(() => chain.ConsumeReceiverKey(uint.MaxValue));
        Assert.Equal(uint.MaxValue - 1, chain.NextGeneration);
        Assert.Equal(uint.MaxValue - 1, chain.NextSenderKey().Generation);
        Assert.Throws<CryptographicException>(() => chain.NextSenderKey());
        Assert.Throws<CryptographicException>(() => chain.ConsumeReceiverKey(uint.MaxValue));
        Assert.Equal(uint.MaxValue, chain.NextGeneration);
    }

    [Fact]
    public void PersistedSecretTreeRejectsExcessKeysAndMalformedDimensions()
    {
        var suite = MlsCipherSuite.PqHybrid0x0020;
        using var tree = new SecretTree(suite, 2, RandomNumberGenerator.GetBytes(suite.HashSize));
        for (uint leaf = 0; leaf < 2; leaf++)
        {
            tree.GetChain(leaf, ContentType.Application).ConsumeReceiverKey(128);
            tree.GetChain(leaf, ContentType.Proposal).ConsumeReceiverKey(128);
        }

        using var restored = SecretTree.DeserializeState(suite, tree.SerializeState());
        Assert.Equal(512, restored.TotalSkippedKeys);
        tree.GetChain(0, ContentType.Application).ConsumeReceiverKey(130);
        Assert.Throws<InvalidDataException>(() => SecretTree.DeserializeState(suite, tree.SerializeState()));

        using var writer = new TlsWriter();
        writer.WriteUint32(2);
        writer.WriteUint32(uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => SecretTree.DeserializeState(suite, writer.ToArray()));
    }

    [Fact]
    public void GroupReceiveBudgetIsSharedAndFailedInputDoesNotAdvanceState()
    {
        var suite = MlsCipherSuite.PqHybrid0x0020;
        var (alicePrivate, alicePublic) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (bobPrivate, bobPublic) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        using var alice = MlsGroupSession.CreateNewGroup(suite, RandomNumberGenerator.GetBytes(16),
            MlsCredential.Basic("alice"u8.ToArray()), alicePrivate, alicePublic);
        using var bobPackage = MlsGroupSession.CreateKeyPackage(suite, MlsCredential.Basic("bob"u8.ToArray()),
            bobPrivate, bobPublic, 0, ulong.MaxValue);
        using var add = alice.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: bobPackage.KeyPackage)]);
        using var bob = MlsGroupSession.JoinFromWelcome(add.WelcomeBytes!, bobPackage);
        var sender = add.NextSession;
        byte[][] messages = new byte[260][];
        byte[][] proposals = new byte[258][];
        for (int i = 0; i < messages.Length; i++)
            messages[i] = sender.SealApplicationMessage("message"u8);
        for (int i = 0; i < proposals.Length; i++)
            proposals[i] = sender.SealProposalMessage(new Proposal(ProposalType.Remove, RemoveLeaf: bob.OwnLeafIndex));
        foreach (int i in new[] { 128, 257 })
        {
            bob.OpenPrivateMessage(messages[i]);
            bob.OpenPrivateMessage(proposals[i]);
        }

        byte[] before = bob.ExportSnapshot();
        Assert.Throws<CryptographicException>(() => bob.OpenPrivateMessage(messages[259]));
        Assert.Equal(before, bob.ExportSnapshot());
        using var reopened = MlsGroupSession.ImportSnapshot(before);
        Assert.Equal("message"u8.ToArray(), reopened.OpenPrivateMessage(messages[0]).Content.ApplicationData);
        Assert.Equal("message"u8.ToArray(), reopened.OpenPrivateMessage(messages[259]).Content.ApplicationData);
        Assert.Throws<CryptographicException>(() => reopened.OpenPrivateMessage(messages[0]));
    }
}
