using System.Security.Cryptography;
using Yinwyr.Core.Calls;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Media;
using Yinwyr.Core.Mls;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class CallMediaKeyTests
{
    private static readonly byte[] CallId = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    [Fact]
    public void Group_Members_Derive_Matching_Directional_SFrame_Keys()
    {
        using var fixture = CreateTwoMemberGroup();
        using var aliceSender = CallMediaKey.CreateOutbound(fixture.Alice, CallId, fixture.AliceDeviceId, CallTrackKind.Audio);
        using var bobReceiver = CallMediaKey.CreateInbound(fixture.Bob, CallId, fixture.Alice.OwnLeafIndex, fixture.AliceDeviceId, CallTrackKind.Audio);
        using var bobSender = CallMediaKey.CreateOutbound(fixture.Bob, CallId, fixture.BobDeviceId, CallTrackKind.Audio);
        using var aliceReceiver = CallMediaKey.CreateInbound(fixture.Alice, CallId, fixture.Bob.OwnLeafIndex, fixture.BobDeviceId, CallTrackKind.Audio);

        Assert.Equal(aliceSender.KeyId, bobReceiver.KeyId);
        Assert.Equal(bobSender.KeyId, aliceReceiver.KeyId);
        Assert.NotEqual(aliceSender.KeyId, bobSender.KeyId);

        byte[] opusFrame = RandomNumberGenerator.GetBytes(160);
        byte[] protectedFrame = aliceSender.Protect(opusFrame);
        Assert.Equal(opusFrame, bobReceiver.Unprotect(protectedFrame));
        Assert.Throws<CryptographicException>(() => bobReceiver.Unprotect(protectedFrame));
        Assert.Throws<CryptographicException>(() => aliceReceiver.Unprotect(protectedFrame));

        byte[] reply = bobSender.Protect("reply"u8);
        Assert.Equal("reply"u8.ToArray(), aliceReceiver.Unprotect(reply));
    }

    [Fact]
    public void One_Owner_Continues_SFrame_Counter_And_Reset_Is_Rejected()
    {
        using var fixture = CreateTwoMemberGroup();
        using var sender = CallMediaKey.CreateOutbound(fixture.Alice, CallId, fixture.AliceDeviceId, CallTrackKind.Video);
        using var receiver = CallMediaKey.CreateInbound(fixture.Bob, CallId, fixture.Alice.OwnLeafIndex,
            fixture.AliceDeviceId, CallTrackKind.Video);
        byte[] first = sender.Protect("frame-0"u8);
        byte[] second = sender.Protect("frame-1"u8);
        SFrameCipher.DecodeHeader(first, out _, out ulong firstCounter, out _);
        SFrameCipher.DecodeHeader(second, out _, out ulong secondCounter, out _);
        Assert.Equal(0UL, firstCounter);
        Assert.Equal(1UL, secondCounter);
        Assert.Equal("frame-0"u8.ToArray(), receiver.Unprotect(first));
        Assert.Equal("frame-1"u8.ToArray(), receiver.Unprotect(second));

        // Replacing a publisher without the single key owner resets to counter 0.
        // The retained receiver fails closed instead of accepting a repeated nonce.
        using var replacement = CallMediaKey.CreateOutbound(fixture.Alice, CallId, fixture.AliceDeviceId,
            CallTrackKind.Video);
        byte[] reset = replacement.Protect("replacement-0"u8);
        SFrameCipher.DecodeHeader(reset, out _, out ulong resetCounter, out _);
        Assert.Equal(0UL, resetCounter);
        Assert.Throws<CryptographicException>(() => receiver.Unprotect(reset));
    }

    [Fact]
    public void Call_Media_Key_Binds_Call_And_Track()
    {
        using var fixture = CreateTwoMemberGroup();
        using var aliceAudio = CallMediaKey.CreateOutbound(fixture.Alice, CallId, fixture.AliceDeviceId, CallTrackKind.Audio);
        using var bobVideo = CallMediaKey.CreateInbound(fixture.Bob, CallId, fixture.Alice.OwnLeafIndex, fixture.AliceDeviceId, CallTrackKind.Video);
        byte[] protectedAudio = aliceAudio.Protect("audio"u8);

        Assert.Throws<CryptographicException>(() => bobVideo.Unprotect(protectedAudio));

        byte[] otherCall = CallId.ToArray();
        otherCall[0] ^= 1;
        using var bobOtherCall = CallMediaKey.CreateInbound(fixture.Bob, otherCall, fixture.Alice.OwnLeafIndex, fixture.AliceDeviceId, CallTrackKind.Audio);
        Assert.Throws<CryptographicException>(() => bobOtherCall.Unprotect(protectedAudio));

        Assert.Throws<CryptographicException>(() =>
            CallMediaKey.CreateInbound(fixture.Bob, CallId, fixture.Alice.OwnLeafIndex, fixture.BobDeviceId, CallTrackKind.Audio));
        Assert.Throws<CryptographicException>(() =>
            CallMediaKey.CreateInbound(fixture.Bob, CallId, (uint)fixture.Bob.Tree.LeafCount, fixture.AliceDeviceId, CallTrackKind.Audio));
    }

    [Fact]
    public void Call_Media_Key_Rotates_When_The_Mls_Epoch_Advances()
    {
        using var fixture = CreateTwoMemberGroup();
        byte[] oldBaseKey = CallMediaKey.DeriveBaseKey(fixture.Alice, CallId, fixture.Alice.OwnLeafIndex,
            fixture.AliceDeviceId, CallTrackKind.Audio);
        byte[] oldCiphertext;
        using (var oldSender = CallMediaKey.CreateOutbound(fixture.Alice, CallId, fixture.AliceDeviceId, CallTrackKind.Audio))
            oldCiphertext = oldSender.Protect("epoch-zero"u8);
        ulong oldEpoch = fixture.Alice.GroupContext.Epoch;

        var commit = fixture.Alice.CreateCommit([]);
        using var nextAlice = commit.NextSession;
        using var nextBob = fixture.Bob.ProcessCommit(fixture.Bob.OpenPrivateMessage(commit.CommitPrivateMessageBytes));
        Assert.NotEqual(oldEpoch, nextAlice.GroupContext.Epoch);

        byte[] newBaseKey = CallMediaKey.DeriveBaseKey(nextAlice, CallId, nextAlice.OwnLeafIndex,
            fixture.AliceDeviceId, CallTrackKind.Audio);
        try
        {
            Assert.NotEqual(Convert.ToHexString(oldBaseKey), Convert.ToHexString(newBaseKey));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(oldBaseKey);
            CryptographicOperations.ZeroMemory(newBaseKey);
        }

        using var newSender = CallMediaKey.CreateOutbound(nextAlice, CallId, fixture.AliceDeviceId, CallTrackKind.Audio);
        using var newReceiver = CallMediaKey.CreateInbound(nextBob, CallId, nextAlice.OwnLeafIndex, fixture.AliceDeviceId, CallTrackKind.Audio);
        byte[] newCiphertext = newSender.Protect("epoch-one"u8);
        Assert.Equal("epoch-one"u8.ToArray(), newReceiver.Unprotect(newCiphertext));
        Assert.Throws<CryptographicException>(() => newReceiver.Unprotect(oldCiphertext));
    }

    [Fact]
    public async Task CallMediaKeyOwner_ReusesKeysAcrossPublisherAndReceiverReplacement()
    {
        using var fixture = CreateTwoMemberGroup();
        var owner = new CallMediaKeyOwner();
        int created = 0;
        Task<CallMediaKey> CreateOutbound(CallTrackKind track, CancellationToken ct)
        {
            created++;
            return Task.FromResult(CallMediaKey.CreateOutbound(fixture.Alice, CallId, fixture.AliceDeviceId, track));
        }
        Task<CallMediaKey> CreateInbound(byte[] device, CallTrackKind track, CancellationToken ct)
        {
            created++;
            return Task.FromResult(CallMediaKey.CreateInbound(fixture.Bob, CallId, fixture.Alice.OwnLeafIndex,
                device, track));
        }

        CallMediaKey video1 = await owner.GetOutboundAsync(CallTrackKind.Video,
            ct => CreateOutbound(CallTrackKind.Video, ct), CancellationToken.None);
        CallMediaKey video2 = await owner.GetOutboundAsync(CallTrackKind.Video,
            ct => CreateOutbound(CallTrackKind.Video, ct), CancellationToken.None);
        CallMediaKey audio = await owner.GetOutboundAsync(CallTrackKind.Audio,
            ct => CreateOutbound(CallTrackKind.Audio, ct), CancellationToken.None);
        Assert.Same(video1, video2);
        Assert.NotSame(video1, audio);
        Assert.Equal(2, created);

        CallMediaKey in1 = await owner.GetInboundAsync(fixture.AliceDeviceId, CallTrackKind.Video,
            ct => CreateInbound(fixture.AliceDeviceId, CallTrackKind.Video, ct), CancellationToken.None);
        CallMediaKey in2 = await owner.GetInboundAsync(fixture.AliceDeviceId, CallTrackKind.Video,
            ct => CreateInbound(fixture.AliceDeviceId, CallTrackKind.Video, ct), CancellationToken.None);
        CallMediaKey inOther = await owner.GetInboundAsync(fixture.AliceDeviceId, CallTrackKind.Audio,
            ct => CreateInbound(fixture.AliceDeviceId, CallTrackKind.Audio, ct), CancellationToken.None);
        Assert.Same(in1, in2);
        Assert.NotSame(in1, inOther);
        Assert.Equal(4, created);

        await owner.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => owner.GetOutboundAsync(CallTrackKind.Video,
            ct => CreateOutbound(CallTrackKind.Video, ct), CancellationToken.None));
    }

    private sealed class TwoMemberGroup : IDisposable
    {
        public required MlsGroupSession Alice { get; init; }
        public required MlsGroupSession Bob { get; init; }
        public required byte[] AliceDeviceId { get; init; }
        public required byte[] BobDeviceId { get; init; }
        public void Dispose()
        {
            Alice.Dispose();
            Bob.Dispose();
        }
    }

    private static TwoMemberGroup CreateTwoMemberGroup()
    {
        var suite = MlsCipherSuite.PqHybrid0x0020;
        byte[] aliceDevice = RandomNumberGenerator.GetBytes(16);
        byte[] bobDevice = RandomNumberGenerator.GetBytes(16);
        ulong now = checked((ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var (aliceSigPrivate, aliceSigPublic) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (bobSigPrivate, bobSigPublic) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        MlsGroupSession? aliceRoot = null;
        try
        {
            aliceRoot = MlsGroupSession.CreateNewGroup(suite, RandomNumberGenerator.GetBytes(32),
                MlsCredential.Basic(aliceDevice), aliceSigPrivate, aliceSigPublic);
            using var bobPackage = MlsGroupSession.CreateKeyPackage(suite, MlsCredential.Basic(bobDevice),
                bobSigPrivate, bobSigPublic, now, now + 3600);
            var add = aliceRoot.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: bobPackage.KeyPackage)]);
            MlsGroupSession alice = add.NextSession;
            MlsGroupSession bob = MlsGroupSession.JoinFromWelcome(add.WelcomeBytes!, bobPackage, nowUnixSeconds: now);
            return new TwoMemberGroup
            {
                Alice = alice,
                Bob = bob,
                AliceDeviceId = aliceDevice,
                BobDeviceId = bobDevice,
            };
        }
        finally
        {
            aliceRoot?.Dispose();
        }
    }
}
