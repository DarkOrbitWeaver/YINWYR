using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Mls;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;
using Xunit;
using TestAccount = Yinwyr.Core.Tests.ContactServiceFixture.TestAccount;

namespace Yinwyr.Core.Tests;

// Two real clients meeting for the first time through the service fixture.
public sealed class FirstConversationTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task EitherPersonCanWriteFirst(bool creatorWrites, bool groupOrdering)
    {
        using var service = new ContactServiceFixture { GroupOrdering = groupOrdering };
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        var (from, to) = creatorWrites ? (creator, requester) : (requester, creator);
        await SyncAsync(to);

        var sent = await IntroduceAsync(from, to, "hello");
        Assert.Equal(MessageDeliveryState.WaitingProof, sent.State);
        var waiting = from.ChatWith(to)!;
        Assert.True(waiting.AwaitsFirstContact);
        Assert.Null(waiting.StatusNote);
        Assert.True(Assert.Single(waiting.Messages).IsPendingSend);
        await from.Lifecycle.SendDirectTextAsync(to.Id, "are you there?");

        await SyncOnceAsync(to);
        // Nothing to read yet, so the other person's list stays as it was.
        Assert.Null(to.ChatWith(from));
        await SyncAsync(to, from);
        await to.Lifecycle.SendDirectTextAsync(from.Id, "hi back");
        await SyncAsync(from, to);

        AssertTexts(from, to, "hello", "are you there?", "hi back");
        AssertTexts(to, from, "hello", "are you there?", "hi back");
        Assert.False(from.ChatWith(to)!.AwaitsFirstContact);
        Assert.All(from.ChatWith(to)!.Messages.Where(m => m.IsOwn), m => Assert.Equal(MessageDeliveryState.Delivered, m.Delivery));
        // Writing to someone pins them but never makes anyone a friend.
        Assert.True(from.Vault.FindContact(to.Id)!.IsNewPerson);
        Assert.True(to.Vault.FindContact(from.Id)!.IsNewPerson);
        Assert.Empty(from.Vault.BuildWorkspaceSnapshot(true, false).Friends);
        Assert.Empty(to.Vault.BuildWorkspaceSnapshot(true, false).Friends);
        Assert.Null(from.Vault.GetEarliestPendingRetryUnixSeconds(Now));
        Assert.Null(to.Vault.GetEarliestPendingRetryUnixSeconds(Now));
    }

    [Fact]
    public async Task BothPeopleWritingAtOnceShareOneChat()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        await SyncAsync(creator, requester);

        await IntroduceAsync(requester, creator, "from requester");
        await IntroduceAsync(creator, requester, "from creator");
        await SyncAsync(creator, requester);

        foreach (var (me, other) in new[] { (creator, requester), (requester, creator) })
            Assert.Equal(["from creator", "from requester"], me.ChatWith(other)!.Messages.Select(m => m.Body).Order());
    }

    [Fact]
    public async Task FirstMessageWaitsUntilTheOtherPersonHasPublishedKeys()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;

        await IntroduceAsync(creator, requester, "hello");
        Assert.Equal(MessageDeliveryState.Queued, Assert.Single(creator.ChatWith(requester)!.Messages).Delivery);
        Assert.True(creator.Vault.GetEarliestPendingRetryUnixSeconds(Now) > Now);

        await SyncAsync(requester);
        MakeDue(creator, requester);
        await SyncAsync(creator, requester);
        AssertTexts(requester, creator, "hello");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALostConnectionResendsTheSameRecord(bool creatorWrites)
    {
        using var service = new ContactServiceFixture { FailPath = "/v1/introductions/put", FailAfterStore = true };
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        var (from, to) = creatorWrites ? (creator, requester) : (requester, creator);
        await SyncAsync(to);

        var sent = await IntroduceAsync(from, to, "hello");
        Assert.Equal(MessageDeliveryState.Queued, sent.State);
        var stored = Assert.Single(service.Waiting(to.Id));
        Assert.True(from.Vault.GetEarliestPendingRetryUnixSeconds(Now) <= Now);

        service.FailPath = null;
        await from.Lifecycle.SyncPendingDirectInboxesAsync();
        var again = Assert.Single(service.Waiting(to.Id));
        Assert.Equal(stored.DeliveryId, again.DeliveryId);
        Assert.Equal(stored.Record, again.Record);
        await SyncAsync(to, from);
        AssertTexts(to, from, "hello");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALostAnswerIsSentAgain(bool creatorWrites)
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        var (from, to) = creatorWrites ? (creator, requester) : (requester, creator);
        await SyncAsync(to);
        await IntroduceAsync(from, to, "hello");

        service.FailPath = "/v1/introductions/put";
        await to.Lifecycle.SyncDirectInboxesAsync();
        Assert.Empty(service.Waiting(to.Id));
        Assert.Empty(service.Waiting(from.Id));
        Assert.NotNull(to.Vault.GetEarliestPendingRetryUnixSeconds(Now));

        service.FailPath = null;
        await to.Lifecycle.SyncPendingDirectInboxesAsync();
        await SyncAsync(from, to);
        AssertTexts(to, from, "hello");
    }

    [Fact]
    public async Task ARequestThatLapsedIsReplaced()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        await IntroduceAsync(requester, creator, "hello");
        var lapsed = Assert.Single(service.Waiting(creator.Id));
        StageRequest(requester, creator, expires: Now - 1);

        await SyncAsync(requester);
        Assert.NotEqual(lapsed.DeliveryId, Assert.Single(service.Waiting(creator.Id)).DeliveryId);
        await SyncAsync(creator, requester);
        AssertTexts(creator, requester, "hello");
    }

    [Fact]
    public async Task AnAnswerThatArrivesAfterTheRequestLapsedStillWorks()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        await IntroduceAsync(requester, creator, "hello");
        StageRequest(requester, creator, expires: Now + 3);
        MakeDue(requester, creator);
        await SyncOnceAsync(requester);
        await SyncOnceAsync(creator);
        Assert.Single(service.Waiting(requester.Id));

        await Task.Delay(TimeSpan.FromSeconds(3.5));
        await SyncAsync(requester, creator);
        AssertTexts(creator, requester, "hello");
    }

    // The answer reached nobody, so the requester asks again and the unused group is replaced.
    [Fact]
    public async Task ANewRequestReplacesAGroupTheOtherPersonNeverJoined()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        await IntroduceAsync(requester, creator, "hello");
        await SyncOnceAsync(creator);
        creator.Vault.OpenDirectChat(requester.Id, Now);
        await creator.Lifecycle.SendDirectTextAsync(requester.Id, "for the first group");
        service.ReplaceWaiting(requester.Id);
        StageRequest(requester, creator, expires: Now - 1);

        await SyncAsync(requester, creator);
        await creator.Lifecycle.SendDirectTextAsync(requester.Id, "for the second group");
        await SyncAsync(requester, creator);
        AssertTexts(requester, creator, "hello", "for the second group");
        Assert.Equal(MessageDeliveryState.Expired, creator.ChatWith(requester)!.Messages.Single(m => m.Body == "for the first group").Delivery);
    }

    [Fact]
    public async Task ReplayedIntroductionsChangeNothing()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        await SyncAsync(requester);
        await IntroduceAsync(requester, creator, "hello");
        var request = Assert.Single(service.Waiting(creator.Id));
        await SyncOnceAsync(creator);
        var response = Assert.Single(service.Waiting(requester.Id));
        await SyncAsync(requester, creator);

        service.ReplaceWaiting(creator.Id, request);
        service.ReplaceWaiting(requester.Id, response);
        await SyncAsync(creator, requester);
        await creator.Lifecycle.SendDirectTextAsync(requester.Id, "still here");
        await SyncAsync(requester, creator);
        AssertTexts(requester, creator, "hello", "still here");
        Assert.Empty(service.Waiting(creator.Id));
        Assert.Empty(service.Waiting(requester.Id));
    }

    [Fact]
    public async Task OnlyARecordSignedByItsSenderPinsAStranger()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        await IntroduceAsync(requester, creator, "hello");
        var real = Assert.Single(service.Waiting(creator.Id));
        byte[] altered = real.Record.ToArray();
        altered[100] ^= 1;
        service.ReplaceWaiting(creator.Id,
            real with { Record = altered, Digest = SHA384.HashData(altered), DeliveryId = RandomNumberGenerator.GetBytes(16) },
            real with { Digest = new byte[48], DeliveryId = RandomNumberGenerator.GetBytes(16) });

        await SyncOnceAsync(creator);
        Assert.Null(creator.Vault.FindContact(requester.Id));
        Assert.Empty(service.Waiting(creator.Id));
    }

    // Correctly signed, but with an expiry that no signed 64-bit time can hold.
    [Fact]
    public async Task AStrangersHostileRequestDoesNotStopTheInbox()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        await IntroduceAsync(requester, creator, "hello");
        var real = Assert.Single(service.Waiting(creator.Id));
        long expires = Now + 1000;
        StageRequest(requester, creator, expires);
        var state = requester.Vault.LoadAccountState()!;
        byte[] request;
        using (var staged = requester.Vault.LoadDirectSetup(creator.Id)!) request = staged.Request;
        byte[] time = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(time, expires);
        request.AsSpan(request.AsSpan().IndexOf(time), 8).Fill(0xff);
        using var hostile = new TlsWriter(request.Length);
        hostile.WriteBytes(request.AsSpan(0, request.Length - 2 - SignaturePrimitives.MlDsa44SignatureSize));
        hostile.WriteVector(SignaturePrimitives.Sign(SignatureAlgorithmKind.MlDsa44, state.MlsSigningPrivateSeed, hostile.WrittenSpan));
        byte[] grant = DirectIntroductionRecordCodec.ParseAndVerify(real.Record, creator.Id, Chain(requester)).Payloads[^1];
        byte[] record = DirectIntroductionRecordCodec.Create(IntroductionKind.Request, Chain(requester), creator.Id, state.OwnDeviceId,
            state.MlsSigningPrivateSeed, hostile.ToArray(), grant);
        service.ReplaceWaiting(creator.Id, real with { Record = record, Digest = SHA384.HashData(record) });

        await SyncOnceAsync(creator);
        Assert.Empty(service.Waiting(creator.Id));
        Assert.Null(creator.ChatWith(requester));
    }

    // An authentic message from a contact whose attachment type doesn't fit in 32 bits.
    [Fact]
    public async Task AContactsHostileMessageDoesNotStopTheInbox()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        await IntroduceAsync(requester, creator, "hello");
        await SyncAsync(creator, requester);
        byte[] group = Convert.FromHexString(creator.ChatWith(requester)!.Id);
        using var manifest = new CborCanonicalWriter();
        manifest.WriteArrayHeader(7);
        manifest.WriteInt(2); manifest.WriteBytes(group); manifest.WriteBytes(new byte[16]); manifest.WriteInt(10);
        manifest.WriteInt(1L << 40); manifest.WriteText("a.bin"); manifest.WriteArrayHeader(0);
        using var hostile = new CborCanonicalWriter();
        hostile.WriteMapHeader(9);
        hostile.WriteInt(1); hostile.WriteText(new string('a', 32));
        hostile.WriteInt(2); hostile.WriteBytes(group);
        hostile.WriteInt(3); hostile.WriteBytes(requester.Id);
        hostile.WriteInt(4); hostile.WriteBytes(requester.DeviceId);
        hostile.WriteInt(5); hostile.WriteInt(Now);
        hostile.WriteInt(6); hostile.WriteInt((int)ApplicationEventKind.FileAttachment);
        hostile.WriteInt(7); hostile.WriteText("");
        hostile.WriteInt(9); hostile.WriteInt(Now);
        hostile.WriteInt(11); hostile.WriteBytes(manifest.ToArray());
        using (var session = requester.Vault.LoadMlsGroupSession(group)!)
        {
            service.Deliver(creator.DeviceId, session.SealBucketedApplicationMessage(hostile.ToArray()));
            requester.Vault.SaveMlsGroupSession(session, Now);
        }

        await requester.Lifecycle.SendDirectTextAsync(creator.Id, "a normal message");
        await SyncAsync(creator, requester);
        AssertTexts(creator, requester, "hello", "a normal message");
    }

    [Fact]
    public async Task ASenderWhoCannotBeCheckedDoesNotHoldUpTheOthers()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        await IntroduceAsync(requester, creator, "hello");
        var real = Assert.Single(service.Waiting(creator.Id));
        var unknown = real with { Sender = RandomNumberGenerator.GetBytes(32), DeliveryId = RandomNumberGenerator.GetBytes(16) };
        service.ReplaceWaiting(creator.Id, unknown, real);

        await SyncAsync(creator, requester);
        AssertTexts(creator, requester, "hello");
        Assert.Equal(unknown.DeliveryId, Assert.Single(service.Waiting(creator.Id)).DeliveryId);
    }

    [Fact]
    public async Task ABlockedPersonCannotStartAChatAgain()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        await IntroduceAsync(requester, creator, "hello");
        await SyncAsync(creator, requester);
        await creator.Lifecycle.BlockContactAsync(requester.Id);

        await requester.Lifecycle.SendDirectTextAsync(creator.Id, "blocked");
        await SyncAsync(requester, creator);
        AssertTexts(creator, requester, "hello");
        Assert.Empty(service.Waiting(requester.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => IntroduceAsync(creator, requester, "no"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnblockingLetsBothPeopleWriteAgain(bool creatorBlocks)
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        var (blocker, other) = creatorBlocks ? (creator, requester) : (requester, creator);
        await IntroduceAsync(requester, creator, "hello");
        await SyncAsync(creator, requester);
        await blocker.Lifecycle.BlockContactAsync(other.Id);
        await blocker.Lifecycle.UnblockContactAsync(other.Id);
        Assert.Equal(FriendTrustState.Pinned, blocker.Vault.FindContact(other.Id)!.Trust);

        await SyncAsync(blocker, other);
        await other.Lifecycle.SendDirectTextAsync(blocker.Id, "one");
        await SyncAsync(blocker, other);
        await blocker.Lifecycle.SendDirectTextAsync(other.Id, "two");
        await SyncAsync(other, blocker);
        AssertTexts(blocker, other, "hello", "one", "two");
        AssertTexts(other, blocker, "hello", "one", "two");
    }

    [Fact]
    public async Task ABlockMadeOfflineReachesTheServiceLater()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        await IntroduceAsync(requester, creator, "hello");
        await SyncAsync(creator, requester);

        service.Offline = true;
        await creator.Lifecycle.SendDirectTextAsync(requester.Id, "queued before the block");
        Assert.True(await creator.Lifecycle.BlockContactAsync(requester.Id));
        Assert.Equal(FriendTrustState.Blocked, creator.Vault.FindContact(requester.Id)!.Trust);
        // Nothing can be sent to a blocked person, so the retry loop has nothing to do for them.
        Assert.Null(creator.Vault.GetEarliestPendingRetryUnixSeconds(Now));
        Assert.True(service.CanWrite(creator.DeviceId));

        service.Offline = false;
        await SyncOnceAsync(creator);
        Assert.False(service.CanWrite(creator.DeviceId));
    }

    [Fact]
    public async Task AddingAFriendOnlyChangesTheFriendsList()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        await IntroduceAsync(requester, creator, "hello");
        await SyncAsync(creator, requester);
        var before = creator.Vault.FindContact(requester.Id)!;
        string chatId = creator.ChatWith(requester)!.Id;
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => creator.Lifecycle.StartDirectCallAsync(chatId));
        Assert.Equal("Add this person as a friend to call them.", refused.Message);

        Assert.True(creator.Vault.SetContactFriend(requester.Id, true, Now));
        Assert.False(creator.ChatWith(requester)!.IsNewPerson);
        Assert.Equal(Convert.ToHexString(requester.Id), Assert.Single(creator.Vault.BuildWorkspaceSnapshot(true, false).Friends).Id);
        Assert.Equal(before.Trust, creator.Vault.FindContact(requester.Id)!.Trust);
        Assert.True(creator.Vault.SetContactFriend(requester.Id, false, Now));
        Assert.Empty(creator.Vault.BuildWorkspaceSnapshot(true, false).Friends);
        await requester.Lifecycle.SendDirectTextAsync(creator.Id, "still works");
        await SyncAsync(creator, requester);
        AssertTexts(creator, requester, "hello", "still works");
    }

    [Fact]
    public async Task ADeletedChatComesBackWithTheNextMessage()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        await IntroduceAsync(requester, creator, "hello");
        await SyncAsync(creator, requester);
        Assert.True(creator.Vault.DeleteLocalConversation(creator.ChatWith(requester)!.Id, Now));

        await requester.Lifecycle.SendDirectTextAsync(creator.Id, "still there?");
        await SyncAsync(creator);
        AssertTexts(creator, requester, "still there?");
    }

    [Fact]
    public async Task AFriendWithNoChatYetCanBeMessagedDirectly()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        await SyncAsync(requester);
        await creator.Lifecycle.VerifyContactAsync(requester.Id, Fingerprint(requester));
        Assert.Null(creator.ChatWith(requester));

        service.Offline = true;
        string chat = creator.Vault.OpenDirectChat(requester.Id, Now);
        await creator.Lifecycle.SendDirectTextAsync(requester.Id, "hello", expectedChatId: chat);
        service.Offline = false;
        await SyncAsync(creator, requester);
        AssertTexts(requester, creator, "hello");
    }

    [Fact]
    public async Task KeyPackagesAreToppedUpDailyAndAfterUse()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        await SyncAsync(requester);
        Assert.Equal(16, service.PackagesLeft(requester.DeviceId));
        Assert.Equal(16, requester.Vault.CountUploadedPackages());
        await SyncAsync(requester);
        Assert.Equal(16, service.PackagesLeft(requester.DeviceId));

        // The creator's claim takes one package from the service. The requester still holds that key until
        // its sync processes the Welcome, so the local count drops only then, and the top-up refills it in that pass.
        await IntroduceAsync(creator, requester, "hello");
        Assert.Equal(15, service.PackagesLeft(requester.DeviceId));
        Assert.Equal(16, requester.Vault.CountUploadedPackages());
        await SyncAsync(requester);
        Assert.Equal(16, service.PackagesLeft(requester.DeviceId));
        Assert.Equal(16, requester.Vault.CountUploadedPackages());

        // A full stock uploads nothing on the daily check.
        requester.Vault.SetKeyPackageStockChecked(Now - 25 * 3600);
        await SyncAsync(requester);
        Assert.Equal(16, service.PackagesLeft(requester.DeviceId));
        Assert.True(requester.Vault.KeyPackageStockCheckedSince(Now - 60));
        await SyncAsync(creator, requester);
        AssertTexts(requester, creator, "hello");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedKeyPackageUploadKeepsTheKeyForAnIncomingMessage(bool accepted)
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        service.FailPath = "/v1/packages/upload";
        service.FailAfterStore = accepted;
        await SyncOnceAsync(requester);
        Assert.Equal(accepted ? 8 : 0, service.PackagesLeft(requester.DeviceId));
        Assert.Equal(8, requester.Vault.LoadPendingPackageUploads(8).Count);

        service.FailPath = null;
        if (!accepted) await SyncOnceAsync(requester);
        await IntroduceAsync(creator, requester, "hello");
        await SyncAsync(requester, creator);
        AssertTexts(requester, creator, "hello");
        Assert.Empty(requester.Vault.LoadPendingPackageUploads(8));
        Assert.Equal(16, service.PackagesLeft(requester.DeviceId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SigningInAfterAnInterruptedRecoveryNeverSubmitsAnotherReset(bool committed)
    {
        using var service = new ContactServiceFixture(allowUnqualifiedRecovery: true);
        await using var old = await service.CreateAccountAsync("retained");
        await using var candidate = service.CreateUnusedInstallation();
        const string password = "a new correct horse battery";
        service.FailPath = "/v1/recovery/reset";
        service.FailAfterStore = committed;
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            candidate.Lifecycle.RecoverAccountAsync(old.RecoveryKey, password, "Replacement", new ContactServiceFixture.PlainKeyProtector()));
        service.FailPath = null;
        service.Paths.Clear();

        if (committed)
            Assert.True(await candidate.Lifecycle.SignInAsync(password));
        else
            await Assert.ThrowsAsync<CryptographicException>(() => candidate.Lifecycle.SignInAsync(password));

        Assert.Equal(committed, candidate.Vault.LoadEnrollment()!.IsConfirmed);
        Assert.DoesNotContain("/v1/recovery/reset", service.Paths);
        if (!committed) Assert.DoesNotContain("/v1/auth/finish", service.Paths);
    }

    [Fact]
    public async Task ClientsRefuseAReplacementRosterEvenWhenTheRelayAndWitnessAcceptIt()
    {
        using var service = new ContactServiceFixture();
        await using var owner = await service.CreateAccountAsync("owner");
        await using var contact = await service.CreateAccountAsync("contact");
        await using var newContact = await service.CreateAccountAsync("newcontact");
        await using var requestedLink = service.CreateUnusedInstallation();
        byte[] confirmedCode = Fingerprint(owner);
        await contact.Lifecycle.VerifyContactAsync(owner.Id, confirmedCode);
        var oldCheckpoint = contact.Vault.ReadPeerCheckpoint(owner.Id)!;

        // The fixture's recovery client can submit the old recovery format, and its witness signs the new head.
        await using var replacement = await service.RecoverAsync(owner);
        Assert.Equal(confirmedCode, Fingerprint(replacement));
        var removal = await Assert.ThrowsAsync<CryptographicException>(() => owner.Lifecycle.SyncDirectInboxesAsync());
        Assert.Contains("can't confirm", removal.Message);
        Assert.Equal(1UL, owner.Vault.ReadDirectoryCheckpoint().Generation);

        await Assert.ThrowsAsync<CryptographicException>(() => contact.Lifecycle.VerifyContactAsync(owner.Id, confirmedCode));
        await Assert.ThrowsAsync<CryptographicException>(() => newContact.Lifecycle.VerifyContactAsync(owner.Id, confirmedCode));
        Assert.Equal(oldCheckpoint.HeadDigest, contact.Vault.ReadPeerCheckpoint(owner.Id)!.HeadDigest);
        Assert.Null(newContact.Vault.ReadPeerCheckpoint(owner.Id));

        byte[] request = await requestedLink.Lifecycle.BeginDeviceLinkAsync(owner.Id, "Linked test");
        var approval = await replacement.Lifecycle.ApproveDeviceRequestAsync(request, new ContactServiceFixture.PlainKeyProtector());
        service.Paths.Clear();
        await Assert.ThrowsAsync<CryptographicException>(() =>
            requestedLink.Lifecycle.CompleteDeviceLinkAsync(approval.ApprovalReturn));
        Assert.DoesNotContain("/v1/link/enroll", service.Paths);
        Assert.False(requestedLink.Vault.HasAccount());
    }

    [Fact]
    public async Task ANormalClientCannotSubmitTheUnqualifiedRecoveryFormat()
    {
        using var service = new ContactServiceFixture();
        await using var owner = await service.CreateAccountAsync("owner");
        await using var replacement = service.CreateUnusedInstallation();
        service.Paths.Clear();

        await Assert.ThrowsAsync<InvalidOperationException>(() => replacement.Lifecycle.RecoverAccountAsync(
            owner.RecoveryKey, "a new correct horse battery", "Replacement", new ContactServiceFixture.PlainKeyProtector()));
        Assert.Empty(service.Paths);
        Assert.False(replacement.Vault.HasAccount());
    }

    [Fact]
    public async Task TheSenderCanDeleteAnUploadedFile()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        await IntroduceAsync(requester, creator, "hello");
        await SyncAsync(creator, requester);
        string chat = creator.ChatWith(requester)!.Id;
        byte[] content = "the plan"u8.ToArray();
        var draft = await requester.Lifecycle.StageDirectFileAsync(chat, "plan.bin", new MemoryStream(content));
        var sent = await requester.Lifecycle.SendDirectAttachmentAsync(creator.Id, chat, draft.Id, null);
        await SyncAsync(creator, requester);
        UploadState Upload(TestAccount account) => account.Vault.ReadMessageDetails(chat, sent.EventId, Now)!.Upload;
        Assert.Equal(UploadState.Available, Upload(requester));
        Assert.Equal(UploadState.None, Upload(creator));

        await Assert.ThrowsAsync<InvalidOperationException>(() => creator.Lifecycle.DeleteUploadedAttachmentAsync(chat, sent.EventId));
        service.Offline = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => requester.Lifecycle.DeleteUploadedAttachmentAsync(chat, sent.EventId));
        Assert.Equal(UploadState.Available, Upload(requester));
        service.Offline = false;
        await requester.Lifecycle.DeleteUploadedAttachmentAsync(chat, sent.EventId);
        Assert.Equal(UploadState.Deleted, Upload(requester));
        var gone = await Assert.ThrowsAsync<HttpRequestException>(() => creator.Lifecycle.OpenDirectAttachmentAsync(chat, sent.EventId));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, gone.StatusCode);
        Assert.Equal(content, await requester.Lifecycle.OpenDirectAttachmentAsync(chat, sent.EventId));
    }

    [Fact]
    public async Task DeletingAFileForEveryoneAlsoDeletesItsUpload()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        await IntroduceAsync(requester, creator, "hello");
        await SyncAsync(creator, requester);
        string chat = creator.ChatWith(requester)!.Id;
        var draft = await requester.Lifecycle.StageDirectFileAsync(chat, "plan.bin", new MemoryStream("the plan"u8.ToArray()));
        var sent = await requester.Lifecycle.SendDirectAttachmentAsync(creator.Id, chat, draft.Id, null);
        await SyncAsync(creator, requester);
        Assert.Equal(1, service.UploadCount);

        await requester.Lifecycle.WithdrawDirectMessageAsync(creator.Id, chat, sent.EventId);

        Assert.Equal(0, service.UploadCount);
        await SyncAsync(creator, requester);
        foreach (var account in new[] { creator, requester })
        {
            var message = (account == creator ? creator.ChatWith(requester) : requester.ChatWith(creator))!.Messages.Single(m => m.Id == sent.EventId);
            Assert.True(message.IsWithdrawn);
            Assert.Null(message.Attachment);
        }
    }

    // Linking a device stops every chat until that device has joined it and exchanged mailbox grants.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASecondDeviceJoinsAChatAndMessagesFlowAgain(bool creatorLinks)
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        var (pc, other) = creatorLinks ? (creator, requester) : (requester, creator);
        await IntroduceAsync(requester, creator, "hello");
        await SyncAsync(creator, requester);

        await using var phone = await LinkAsync(service, pc);
        await other.Lifecycle.SendDirectTextAsync(pc.Id, "sent while linking");
        await pc.Lifecycle.SendDirectTextAsync(other.Id, "from the first device");
        await SyncAsync(other, pc);
        Assert.Contains("adding another device", other.ChatWith(pc)!.StatusNote);
        Assert.Contains("isn't in this chat yet", pc.ChatWith(other)!.StatusNote);

        string chat = await phone.Lifecycle.OpenChatWithAsync(other.Id, Fingerprint(other));
        await JoinChatAsync(phone, pc, other);
        await phone.Lifecycle.SendDirectTextAsync(other.Id, "from the phone", expectedChatId: chat);
        await other.Lifecycle.SendDirectTextAsync(pc.Id, "to both");
        await SyncAsync(phone, other, pc);

        string[] texts = ["from the first device", "from the phone", "sent while linking", "to both"];
        foreach (var (device, peer) in new[] { (pc, other), (phone, other), (other, pc) })
            Assert.Equal(texts, device.ChatWith(peer)!.Messages.Select(m => m.Body).Where(b => b != "hello").Order(StringComparer.Ordinal));
        Assert.Null(other.ChatWith(pc)!.StatusNote);
        Assert.Null(pc.ChatWith(other)!.StatusNote);

        // This chat has changed devices, so it needs ordering. Without it the other chats still have to work.
        service.GroupOrdering = false;
        await using var third = await service.CreateAccountAsync("noor");
        await SyncAsync(third);
        await IntroduceAsync(third, other, "hello from a third person");
        await SyncAsync(other, third);
        AssertTexts(other, third, "hello from a third person");
    }

    // A new phone doesn't have the older messages, so reactions to them can never be applied there.
    [Fact]
    public async Task ReactionsToMessagesANewPhoneNeverHadDoNotStopItsInbox()
    {
        const int Older = 70;
        using var service = new ContactServiceFixture();
        var (pc, other) = await service.CreatePairAsync();
        await using var first = pc;
        await using var second = other;
        await IntroduceAsync(other, pc, "hello");
        await SyncAsync(pc, other);
        for (int i = 0; i < Older; i++) await pc.Lifecycle.SendDirectTextAsync(other.Id, $"older {i}");
        await SyncAsync(other, pc);
        var older = other.ChatWith(pc)!.Messages.Where(m => m.Body.StartsWith("older", StringComparison.Ordinal)).ToArray();
        Assert.Equal(Older, older.Length);

        await using var phone = await LinkAsync(service, pc);
        await phone.Lifecycle.OpenChatWithAsync(other.Id, Fingerprint(other));
        await JoinChatAsync(phone, pc, other);
        foreach (var message in older)
            Assert.Null((await other.Lifecycle.SendDirectReactionAsync(pc.Id, other.ChatWith(pc)!.Id, message.Id, "👍")).ErrorMessage);
        await other.Lifecycle.SendDirectTextAsync(pc.Id, "after the reactions");
        await SyncAsync(phone, pc, phone, pc);

        Assert.Equal("after the reactions", pc.ChatWith(other)!.Messages[^1].Body);
        AssertTexts(phone, other, "after the reactions");
    }

    // Removing a lost phone must not stop the chats it was in, on either side.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChatsGoOnAfterADeviceIsRemoved(bool friendWritesFirst)
    {
        using var service = new ContactServiceFixture();
        var (pc, other) = await service.CreatePairAsync();
        await using var first = pc;
        await using var second = other;
        await using var phone = await JoinedPhoneAsync(service, pc, other);

        await pc.Lifecycle.RevokeDeviceAsync(phone.DeviceId, new ContactServiceFixture.PlainKeyProtector());
        var (writer, reader) = friendWritesFirst ? (other, pc) : (pc, other);
        // The step that takes the phone out is stored, and then its answer is lost.
        service.FailPath = "/v1/groups/advance";
        service.FailAfterStore = true;
        await writer.Lifecycle.SendDirectTextAsync(reader.Id, "after the phone was removed");
        service.FailPath = null;
        await SyncAsync(writer, reader);
        await reader.Lifecycle.SendDirectTextAsync(writer.Id, "still here");
        await SyncAsync(writer, reader);

        string[] texts = ["hello", "after the phone was removed", "still here"];
        Assert.Equal(texts, pc.ChatWith(other)!.Messages.Select(m => m.Body));
        Assert.Equal(texts, other.ChatWith(pc)!.Messages.Select(m => m.Body));
        Assert.Empty(phone.ChatWith(other)!.Messages);
    }

    // Someone who was away sees every device change at once and has to follow each step in order, also those with
    // devices that are gone by now. What was written in between belongs to them all the same.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFriendWhoWasAwayFollowsEveryDeviceChange(bool phoneRemovesPhone)
    {
        using var service = new ContactServiceFixture();
        var (pc, other) = await service.CreatePairAsync();
        await using var first = pc;
        await using var second = other;
        await IntroduceAsync(other, pc, "hello");
        await SyncAsync(pc, other);

        await pc.Lifecycle.SendDirectTextAsync(other.Id, "with one device");
        await using var phone = await LinkAsync(service, pc);
        await phone.Lifecycle.OpenChatWithAsync(other.Id, Fingerprint(other));
        await JoinChatAsync(phone, pc, other, otherIsAway: true);
        await pc.Lifecycle.SendDirectTextAsync(other.Id, "with a phone");
        await pc.Lifecycle.RevokeDeviceAsync(phone.DeviceId, new ContactServiceFixture.PlainKeyProtector());
        await pc.Lifecycle.SendDirectTextAsync(other.Id, "without the phone");
        await using var newPhone = await LinkAsync(service, pc);
        await newPhone.Lifecycle.OpenChatWithAsync(other.Id, Fingerprint(other));
        await JoinChatAsync(newPhone, pc, other, otherIsAway: true);
        if (phoneRemovesPhone)
        {
            // The step that takes the last phone out is refused by nobody, whoever makes it.
            await pc.Lifecycle.RevokeDeviceAsync(newPhone.DeviceId, new ContactServiceFixture.PlainKeyProtector());
            await SyncOnceAsync(pc);
        }

        await other.Lifecycle.SendDirectTextAsync(pc.Id, "I was away");
        await SyncAsync(other, pc);
        await pc.Lifecycle.SendDirectTextAsync(other.Id, "welcome back");
        await SyncAsync(other, pc);
        string[] texts = ["hello", "with one device", "with a phone", "without the phone", "I was away", "welcome back"];
        Assert.Equal(texts.Order(), pc.ChatWith(other)!.Messages.Select(m => m.Body).Order());
        Assert.Equal(texts.Order(), other.ChatWith(pc)!.Messages.Select(m => m.Body).Order());
        Assert.All(pc.ChatWith(other)!.Messages, m => Assert.Equal(MessageDeliveryState.Delivered, m.Delivery));
    }

    [Fact]
    public async Task ACallWhoseOpeningReplyWasLostIsLeft()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        await IntroduceAsync(requester, creator, "hello");
        await SyncAsync(creator, requester);
        Assert.True(creator.Vault.SetContactFriend(requester.Id, true, Now));

        service.FailPath = "/v1/calls/open";
        service.FailAfterStore = true;
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            creator.Lifecycle.StartDirectCallAsync(creator.ChatWith(requester)!.Id));

        Assert.Empty(service.OpenCalls);
    }

    // The message was on its way when the phone was removed. It comes from a device that stays.
    [Fact]
    public async Task AMessageSentBeforeADeviceWasRemovedStillArrives()
    {
        using var service = new ContactServiceFixture();
        var (pc, other) = await service.CreatePairAsync();
        await using var first = pc;
        await using var second = other;
        await using var phone = await JoinedPhoneAsync(service, pc, other);

        await other.Lifecycle.SendDirectTextAsync(pc.Id, "on its way");
        await phone.Lifecycle.SendDirectTextAsync(other.Id, "from the lost phone");
        await pc.Lifecycle.RevokeDeviceAsync(phone.DeviceId, new ContactServiceFixture.PlainKeyProtector());
        await SyncAsync(pc, other);
        AssertTexts(pc, other, "hello", "on its way");
        AssertTexts(other, pc, "hello", "on its way");
        Assert.Equal(MessageDeliveryState.Delivered, other.ChatWith(pc)!.Messages[^1].Delivery);
    }

    // The step was stored on this device but never reached the service, and by then the device list had changed again.
    [Fact]
    public async Task AStoredStepIsStillOfferedAfterTheDeviceListChanged()
    {
        using var service = new ContactServiceFixture();
        var (pc, other) = await service.CreatePairAsync();
        await using var first = pc;
        await using var second = other;
        await using var phone = await JoinedPhoneAsync(service, pc, other);

        await pc.Lifecycle.RevokeDeviceAsync(phone.DeviceId, new ContactServiceFixture.PlainKeyProtector());
        service.FailPath = "/v1/groups/advance";
        await SyncOnceAsync(pc);
        await Assert.ThrowsAnyAsync<Exception>(() => pc.Lifecycle.RepairDirectGroupAsync(other.Id));
        service.FailPath = null;
        await pc.Lifecycle.SetDiscoveryModeAsync(true, new ContactServiceFixture.PlainKeyProtector());

        await pc.Lifecycle.SendDirectTextAsync(other.Id, "after all that");
        await SyncAsync(other, pc);
        AssertTexts(other, pc, "hello", "after all that");
    }

    // The usual way to replace a phone: remove the old one, link the new one, and only then open the chat.
    [Fact]
    public async Task ANewPhoneCanTakeThePlaceOfARemovedOne()
    {
        using var service = new ContactServiceFixture();
        var (pc, other) = await service.CreatePairAsync();
        await using var first = pc;
        await using var second = other;
        await using var phone = await JoinedPhoneAsync(service, pc, other);

        await pc.Lifecycle.RevokeDeviceAsync(phone.DeviceId, new ContactServiceFixture.PlainKeyProtector());
        await using var newPhone = await LinkAsync(service, pc);
        await newPhone.Lifecycle.OpenChatWithAsync(other.Id, Fingerprint(other));
        await JoinChatAsync(newPhone, pc, other);
        await other.Lifecycle.SendDirectTextAsync(pc.Id, "to the new phone");
        await SyncAsync(newPhone, other, pc);
        Assert.Contains("to the new phone", newPhone.ChatWith(other)!.Messages.Select(m => m.Body));
        Assert.Contains("to the new phone", pc.ChatWith(other)!.Messages.Select(m => m.Body));
    }

    // Each device keeps the salt its password was set with, and a reset replaces it for the whole account.
    [Fact]
    public async Task APasswordResetOnOneDeviceWorksOnTheOthers()
    {
        const string Old = "correct horse battery staple", New = "another correct horse battery";
        using var service = new ContactServiceFixture();
        await using var pc = await service.CreateAccountAsync("mira");
        await using var phone = await LinkAsync(service, pc);
        await using var stranger = await service.CreateAccountAsync("stranger");
        await Assert.ThrowsAsync<RecoveryKeyRefusedException>(() => phone.Lifecycle.ResetPasswordAsync(stranger.RecoveryKey, New));
        await phone.Lifecycle.ResetPasswordAsync(pc.RecoveryKey, New);

        await Assert.ThrowsAnyAsync<HttpRequestException>(() => pc.Lifecycle.SignInAsync(Old));
        Assert.True(await pc.Lifecycle.SignInAsync(New));
        // The new salt is saved, so the next sign-in needs one attempt.
        service.Paths.Clear();
        Assert.True(await pc.Lifecycle.SignInAsync(New));
        Assert.Single(service.Paths, path => path == "/v1/auth/finish");

        await pc.Lifecycle.RevokeDeviceAsync(phone.DeviceId, new ContactServiceFixture.PlainKeyProtector());
        await Assert.ThrowsAsync<DeviceRemovedException>(() => phone.Lifecycle.SignInAsync(New));
    }

    // The same answer whether the service says so or this device already read it in the account log.
    [Fact]
    public async Task ADeviceReplacedByAccountRecoveryIsToldItWasRemoved()
    {
        using var service = new ContactServiceFixture(allowUnqualifiedRecovery: true);
        await using var old = await service.CreateAccountAsync("mira");
        await using var recovered = await service.RecoverAsync(old);

        await Assert.ThrowsAsync<DeviceRemovedException>(() => old.Lifecycle.SignInAsync("a new correct horse battery"));
        await Assert.ThrowsAnyAsync<Exception>(() => old.Lifecycle.SynchronizeSiblingGrantsAsync());
        Assert.True(old.Vault.LoadAccountState()!.IsRetired);
        service.Paths.Clear();
        await Assert.ThrowsAsync<DeviceRemovedException>(() => old.Lifecycle.SignInAsync("a new correct horse battery"));
        await Assert.ThrowsAsync<DeviceRemovedException>(() => old.Lifecycle.ResetPasswordAsync(old.RecoveryKey, "a third correct horse battery"));
        await Assert.ThrowsAsync<DeviceRemovedException>(() => old.Lifecycle.RenewSessionAsync());
        Assert.Empty(service.Paths);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SyncChecksWhetherAnExpiredSessionWasRevoked(bool revoked)
    {
        using var service = new ContactServiceFixture();
        await using var owner = await service.CreateAccountAsync("mira");
        await using var phone = await LinkAsync(service, owner);
        service.BeforeRequest = async path =>
        {
            if (path != "/v1/introductions/list") return;
            service.BeforeRequest = null;
            if (revoked) await owner.Lifecycle.RevokeDeviceAsync(phone.DeviceId, new ContactServiceFixture.PlainKeyProtector());
            service.EndSessions(phone.DeviceId);
        };

        if (revoked)
            await Assert.ThrowsAsync<DeviceRemovedException>(() => phone.Lifecycle.SyncDirectInboxesAsync());
        else
            await Assert.ThrowsAsync<SessionExpiredException>(() => phone.Lifecycle.SyncDirectInboxesAsync());
        Assert.Equal(revoked, phone.Vault.LoadAccountState()!.IsRetired);
    }

    [Fact]
    public async Task DirectChatsShareOneMailboxScan()
    {
        using var service = new ContactServiceFixture();
        await using var owner = await service.CreateAccountAsync("mira");
        await using var first = await service.CreateAccountAsync("jonas");
        await using var second = await service.CreateAccountAsync("hana");
        await SyncAsync(first, second, owner);
        await IntroduceAsync(owner, first, "one");
        await SyncAsync(first, owner);
        await IntroduceAsync(owner, second, "two");
        await SyncAsync(second, owner, first);
        AssertTexts(first, owner, "one");
        AssertTexts(second, owner, "two");
        service.Paths.Clear();
        await owner.Lifecycle.SyncDirectInboxesAsync();
        Assert.Single(service.Paths, path => path == "/v1/inbox/pull");
        Assert.Single(service.Paths, path => path == "/v1/groups/check");
        Assert.DoesNotContain("/v1/groups/read", service.Paths);
        service.RateLimitedPeer = first.Id;
        service.Paths.Clear();
        Assert.Equal(12, (await owner.Lifecycle.SyncDirectInboxesAsync()).RetryAfterSeconds);
        Assert.DoesNotContain("/v1/lookup", service.Paths);
        Assert.DoesNotContain("/v1/inbox/pull", service.Paths);
        service.RateLimitedPeer = null;
        await first.Lifecycle.SendDirectTextAsync(owner.Id, "first");
        await second.Lifecycle.SendDirectTextAsync(owner.Id, "second");
        var result = await owner.Lifecycle.SyncDirectInboxesAsync();
        AssertTexts(owner, first, "one", "first");
        AssertTexts(owner, second, "two", "second");
        Assert.Equal(2, result.Received.Count);
        Assert.Empty((await owner.Lifecycle.SyncDirectInboxesAsync()).Received);
    }

    // The app notifies for what a sync pass reports, so that has to be new messages and nothing else.
    [Fact]
    public async Task ASyncReportsNewMessagesOnly()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        await IntroduceAsync(requester, creator, "hello");
        await SyncAsync(creator, requester);
        await creator.Lifecycle.SendDirectTextAsync(requester.Id, "hi back");

        var arrived = await requester.Lifecycle.SyncDirectInboxesAsync();
        Assert.Equal(1, Assert.Single(arrived.Received).Count);
        // Only the receipt for "hi back" is waiting now.
        var receipt = await creator.Lifecycle.SyncDirectInboxesAsync();
        Assert.True(receipt.Changed);
        Assert.Empty(receipt.Received);

        // The message is stored and acknowledged, then the connection drops within the same pass.
        await creator.Lifecycle.SendDirectTextAsync(requester.Id, "are you there?");
        service.FailPath = "/v1/groups/read";
        var interrupted = await requester.Lifecycle.SyncDirectInboxesAsync();
        service.FailPath = null;
        Assert.True(interrupted.Changed);
        Assert.Equal("are you there?", Assert.Single(interrupted.Received).Preview);
        Assert.Empty((await requester.Lifecycle.SyncDirectInboxesAsync()).Received);
    }

    // Recovering an account keeps the person but replaces every device, so their contacts are warned and
    // nothing is exchanged until the safety codes were compared. After that the chat has to work again.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARecoveredPersonCanBeMessagedAgainOnceTheCodesMatch(bool creatorRecovers)
    {
        using var service = new ContactServiceFixture(allowUnqualifiedRecovery: true);
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        var (lost, friend) = creatorRecovers ? (creator, requester) : (requester, creator);
        await IntroduceAsync(friend, lost, "hello");
        await SyncAsync(lost, friend);

        await using var recovered = await service.RecoverAsync(lost);
        await SyncAsync(recovered);
        await IntroduceAsync(recovered, friend, "it's me again");
        await SyncAsync(friend, recovered);
        Assert.Equal(FriendTrustState.IdentityChanged, friend.Vault.FindContact(lost.Id)!.Trust);
        Assert.Equal(["hello"], friend.ChatWith(lost)!.Messages.Select(m => m.Body));
        Assert.Equal(MessageDeliveryState.Failed, (await friend.Lifecycle.SendDirectTextAsync(lost.Id, "who is this?")).State);
        Assert.Single(service.Waiting(friend.Id));

        await friend.Lifecycle.VerifyContactAsync(lost.Id, Fingerprint(recovered));
        Assert.Equal(FriendTrustState.Verified, friend.Vault.FindContact(lost.Id)!.Trust);
        string chat = friend.Vault.OpenDirectChat(lost.Id, Now);
        await SyncAsync(friend, recovered);
        await friend.Lifecycle.SendDirectTextAsync(lost.Id, "welcome back", expectedChatId: chat);
        await SyncAsync(recovered, friend);
        AssertTexts(recovered, friend, "it's me again", "welcome back");
        Assert.Equal(["it's me again", "welcome back"], friend.Vault.BuildWorkspaceSnapshot(true, false).Conversations
            .Single(c => c.Id == chat).Messages.Select(m => m.Body));
    }

    // A saved safety code can stop matching what the directory publishes without anybody doing
    // anything wrong, for example after a restored backup or an older build wrote the pin. Comparing
    // the code that exists now has to connect the chat again instead of leaving a failure with no way out.
    [Fact]
    public async Task AStaleSavedSafetyCodeIsReplacedOnceTheCurrentCodesMatch()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        await IntroduceAsync(requester, creator, "hello");
        await SyncAsync(creator, requester);

        byte[] stranger = RandomNumberGenerator.GetBytes(32);
        creator.Vault.RunWriteTransaction((conn, tx) =>
        {
            using var command = conn.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "UPDATE contacts SET recovery_pub=$root WHERE account_id=$id;";
            command.Parameters.AddWithValue("$root", stranger);
            command.Parameters.AddWithValue("$id", requester.Id);
            command.ExecuteNonQuery();
        });

        // The send cannot be sealed to an identity the device cannot account for. It says so, and the
        // contact stops sending until somebody compares the two codes.
        var refused = await Assert.ThrowsAsync<ContactIdentityMismatchException>(
            () => creator.Lifecycle.SendDirectTextAsync(requester.Id, "still there?"));
        Assert.Contains("Compare the codes", refused.Message);
        Assert.Equal(FriendTrustState.IdentityChanged, creator.Vault.FindContact(requester.Id)!.Trust);

        // The code that can be compared is the one the directory publishes now.
        Assert.Equal(Fingerprint(requester), await creator.Lifecycle.ReadCurrentContactRootAsync(requester.Id));

        await creator.Lifecycle.VerifyContactAsync(requester.Id, Fingerprint(requester));
        var contact = creator.Vault.FindContact(requester.Id)!;
        Assert.Equal(FriendTrustState.Verified, contact.Trust);
        Assert.Equal(Fingerprint(requester), RecoveryKeyCodec.ComputeRootFingerprint(contact.RecoveryPublicKey));

        string chat = creator.Vault.OpenDirectChat(requester.Id, Now);
        await SyncAsync(creator, requester);
        await requester.Lifecycle.SendDirectTextAsync(creator.Id, "it's me again");
        await SyncAsync(creator, requester);
        var resumed = await creator.Lifecycle.SendDirectTextAsync(requester.Id, "welcome back", expectedChatId: chat);
        Assert.NotEqual(MessageDeliveryState.Failed, resumed.State);
        await SyncAsync(requester, creator);
        // The text that failed while the codes disagreed was held, not lost, so the chat keeps its order.
        var texts = creator.ChatWith(requester)!.Messages.Select(m => m.Body).ToArray();
        Assert.Equal("hello", texts[0]);
        Assert.Equal("welcome back", texts[^1]);
    }

    // Every device has to receive everything another device seals, receipts included.
    // Otherwise the missing steps add up until the chat stops on the device that was left out.
    [Fact]
    public async Task ManyMessagesFromOneDeviceDontStopTheChatOnTheOther()
    {
        using var service = new ContactServiceFixture();
        var (pc, other) = await service.CreatePairAsync();
        await using var first = pc;
        await using var second = other;
        await IntroduceAsync(other, pc, "hello");
        await SyncAsync(pc, other);
        await using var phone = await LinkAsync(service, pc);
        await phone.Lifecycle.OpenChatWithAsync(other.Id, Fingerprint(other));
        await JoinChatAsync(phone, pc, other);

        for (int i = 0; i < LeafRatchetChain.MaxForwardSkip + 2; i++)
            await phone.Lifecycle.SendDirectTextAsync(other.Id, "from the phone");
        await SyncAsync(other, phone, pc, other, phone);
        await other.Lifecycle.SendDirectTextAsync(pc.Id, "still there?");
        await SyncAsync(other, pc);

        Assert.Equal("still there?", pc.ChatWith(other)!.Messages[^1].Body);
        Assert.All(phone.ChatWith(other)!.Messages.Where(m => m.IsOwn), m => Assert.Equal(MessageDeliveryState.Delivered, m.Delivery));
        byte[] group = Convert.FromHexString(pc.ChatWith(other)!.Id);
        Assert.All(new[] { pc, phone, other }, device => Assert.Empty(device.Vault.GetReceiveGaps(group)));

        // A receipt is forgotten once every device has it.
        for (int i = 0; i < 3; i++) await SyncAsync(pc, phone, other);
        Assert.All(new[] { pc, phone, other }, device => Assert.Equal(0, device.Vault.RunRead(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM events WHERE event_type = 'receipt';";
            return Convert.ToInt32(command.ExecuteScalar());
        })));
    }

    private static async Task<TestAccount> LinkAsync(ContactServiceFixture service, TestAccount pc)
    {
        var phone = await service.LinkDeviceAsync(pc);
        for (int i = 0; i < 3; i++)
            foreach (var device in new[] { pc, phone }) await device.Lifecycle.SynchronizeSiblingGrantsAsync();
        return phone;
    }

    [Fact]
    public async Task SavedMessagesSyncAcrossLinkedDevicesAndPromoteToSynced()
    {
        using var service = new ContactServiceFixture();
        var (first, other) = await service.CreatePairAsync();
        await using var pc = first;
        await using var _unused = other;
        await using var phone = await LinkAsync(service, pc);

        var pcSaved = pc.Vault.EnsureSavedConversation()!;
        var phoneSaved = phone.Vault.EnsureSavedConversation()!;
        Assert.Equal(pcSaved.ChatId, phoneSaved.ChatId);

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string eventId = pc.Vault.AppendSavedText(pcSaved.ChatId, "grocery list", null, now);
        var beforeSync = Assert.Single(pc.Vault.ReadConversationWindow(pcSaved.ChatId, null)!.Messages);
        Assert.Equal(MessageDeliveryState.Queued, beforeSync.Delivery);

        Assert.True((await pc.Lifecycle.SyncDirectInboxesAsync()).Changed);
        var afterSend = Assert.Single(pc.Vault.ReadConversationWindow(pcSaved.ChatId, null)!.Messages);
        Assert.Equal(MessageDeliveryState.Synced, afterSend.Delivery);

        service.FailPath = "/v1/owner/ack";
        await Assert.ThrowsAsync<HttpRequestException>(() => phone.Lifecycle.SynchronizeSiblingGrantsAsync());
        service.FailPath = null;
        Assert.True((await phone.Lifecycle.SyncDirectInboxesAsync()).Changed);
        var received = Assert.Single(phone.Vault.ReadConversationWindow(phoneSaved.ChatId, null)!.Messages);
        Assert.Equal(eventId, received.Id);
        Assert.Equal("grocery list", received.Body);
        Assert.Equal(MessageDeliveryState.Synced, received.Delivery);

        Assert.True(pc.Vault.EditSavedMessage(pcSaved.ChatId, eventId, "grocery list updated", received.Revision!.Value, now + 1));
        Assert.True(await pc.Lifecycle.SynchronizeSiblingGrantsAsync());
        Assert.True(await phone.Lifecycle.SynchronizeSiblingGrantsAsync());
        var edited = Assert.Single(phone.Vault.ReadConversationWindow(phoneSaved.ChatId, null)!.Messages);
        Assert.Equal("grocery list updated", edited.Body);
        Assert.True(edited.IsEdited);

        Assert.True(pc.Vault.WithdrawSavedMessage(pcSaved.ChatId, eventId, now + 2));
        Assert.True(await pc.Lifecycle.SynchronizeSiblingGrantsAsync());
        Assert.True(await phone.Lifecycle.SynchronizeSiblingGrantsAsync());
        var withdrawn = Assert.Single(phone.Vault.ReadConversationWindow(phoneSaved.ChatId, null)!.Messages);
        Assert.True(withdrawn.IsWithdrawn);

        byte[] content = "Saved attachment"u8.ToArray();
        using var source = new MemoryStream(content, writable: false);
        var draft = await pc.Vault.StageFileAttachmentAsync(pcSaved.GroupId, "note.bin", source, default, pcSaved.ChatId, "Caption");
        string fileId = pc.Vault.AppendSavedAttachment(pcSaved.ChatId, draft, null, now + 3);
        Assert.Equal(MessageDeliveryState.Queued, pc.Vault.ReadConversationWindow(pcSaved.ChatId, null)!.Messages.Single(m => m.Id == fileId).Delivery);
        Assert.True((await pc.Lifecycle.SyncPendingDirectInboxesAsync()).Changed);
        Assert.True((await phone.Lifecycle.SyncDirectInboxesAsync()).Changed);
        Assert.Equal(MessageDeliveryState.Synced, pc.Vault.ReadConversationWindow(pcSaved.ChatId, null)!.Messages.Single(m => m.Id == fileId).Delivery);
        var receivedFile = phone.Vault.ReadConversationWindow(phoneSaved.ChatId, null)!.Messages.Single(m => m.Id == fileId);
        Assert.Equal("Caption", receivedFile.Attachment?.Caption);
        using (var stored = phone.Vault.ReadMessageAttachment(phoneSaved.ChatId, fileId, phoneSaved.GroupId))
            Assert.Empty(stored.Ciphertext);
        byte[] downloaded = await phone.Lifecycle.OpenDirectAttachmentAsync(phoneSaved.ChatId, fileId);
        try { Assert.Equal(content, downloaded); }
        finally { CryptographicOperations.ZeroMemory(downloaded); }
    }

    [Fact]
    public async Task NewDeviceReceivesOnlyMessagesSentAfterLinking()
    {
        using var service = new ContactServiceFixture();
        await using var pc = await service.CreateAccountAsync("mira");
        var pcSaved = pc.Vault.EnsureSavedConversation()!;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string earlyId = pc.Vault.AppendSavedText(pcSaved.ChatId, "before linking", null, now);

        await using var phone = await service.LinkDeviceAsync(pc);
        for (int i = 0; i < 3; i++)
            foreach (var device in new[] { pc, phone }) await device.Lifecycle.SynchronizeSiblingGrantsAsync();

        var phoneSaved = phone.Vault.EnsureSavedConversation()!;
        Assert.Empty(phone.Vault.ReadConversationWindow(phoneSaved.ChatId, null)!.Messages);

        string lateId = pc.Vault.AppendSavedText(pcSaved.ChatId, "after linking", null, now + 1);
        Assert.NotEqual(earlyId, lateId);
        Assert.True((await pc.Lifecycle.SyncDirectInboxesAsync()).Changed);
        Assert.True(await phone.Lifecycle.SynchronizeSiblingGrantsAsync());
        var received = Assert.Single(phone.Vault.ReadConversationWindow(phoneSaved.ChatId, null)!.Messages);
        Assert.Equal(lateId, received.Id);
        Assert.Equal("after linking", received.Body);
    }

    [Fact]
    public async Task OwnerSyncMergesConversationPreferencesAndReadsOnlyTheSelectedMessages()
    {
        using var service = new ContactServiceFixture();
        var (first, second) = await service.CreatePairAsync();
        await using var pc = first;
        await using var contact = second;
        await IntroduceAsync(contact, pc, "hello");
        await SyncAsync(pc, contact);
        await using var phone = await LinkAsync(service, pc);

        var pcChat = pc.ChatWith(contact)!;
        Assert.True(pc.Vault.TryUpdateConversation(pcChat, pcChat with { IsPinned = true }));
        await pc.Lifecycle.SyncPendingDirectInboxesAsync();
        await phone.Lifecycle.SynchronizeSiblingGrantsAsync();
        Assert.Null(phone.ChatWith(contact));

        await phone.Lifecycle.OpenChatWithAsync(contact.Id, Fingerprint(contact));
        await JoinChatAsync(phone, pc, contact);
        var phoneChat = phone.ChatWith(contact)!;
        Assert.Equal(pcChat.Id, phoneChat.Id);
        Assert.True(phoneChat.IsPinned);

        pcChat = pc.ChatWith(contact)!;
        Assert.True(pc.Vault.TryUpdateConversation(pcChat, pcChat with { IsPinned = false, IsArchived = true }));
        Assert.True(phone.Vault.TryUpdateConversation(phoneChat, phoneChat with { IsMuted = true }));
        await pc.Lifecycle.SyncPendingDirectInboxesAsync();
        await phone.Lifecycle.SyncPendingDirectInboxesAsync();
        await pc.Lifecycle.SyncDirectInboxesAsync();
        foreach (var device in new[] { pc, phone })
        {
            var chat = device.ChatWith(contact)!;
            Assert.True(chat.IsArchived);
            Assert.True(chat.IsMuted);
            Assert.False(chat.IsPinned);
        }

        await contact.Lifecycle.SendDirectTextAsync(pc.Id, "Leave unread");
        await contact.Lifecycle.SendDirectTextAsync(pc.Id, "Read on desktop");
        await pc.Lifecycle.SyncDirectInboxesAsync();
        var selected = pc.ChatWith(contact)!.Messages.Single(m => m.Body == "Read on desktop");
        Assert.True(selected.IsUnread);
        pc.Vault.MarkVisibleMessagesRead(pcChat.Id, [selected.Id]);
        await pc.Lifecycle.SyncPendingDirectInboxesAsync();
        await phone.Lifecycle.SynchronizeSiblingGrantsAsync();
        Assert.DoesNotContain(phone.ChatWith(contact)!.Messages, m => m.Id == selected.Id);
        await phone.Lifecycle.SyncDirectInboxesAsync();

        var received = phone.ChatWith(contact)!.Messages;
        Assert.False(received.Single(m => m.Id == selected.Id).IsUnread);
        Assert.True(received.Single(m => m.Body == "Leave unread").IsUnread);
        Assert.False(contact.ChatWith(pc)!.IsMuted);

        Assert.True(phone.Vault.DeleteLocalConversation(phoneChat.Id, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        pcChat = pc.ChatWith(contact)!;
        Assert.True(pc.Vault.TryUpdateConversation(pcChat, pcChat with { IsArchived = false, IsPinned = true }));
        await pc.Lifecycle.SyncPendingDirectInboxesAsync();
        await phone.Lifecycle.SynchronizeSiblingGrantsAsync();
        Assert.Null(phone.ChatWith(contact));
        Assert.True(phone.Vault.RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT is_archived=1 AND is_pinned=0 FROM conversations WHERE chat_id=$chat;";
            cmd.Parameters.AddWithValue("$chat", phoneChat.Id);
            return Convert.ToInt64(cmd.ExecuteScalar()) == 1;
        }));
    }

    private static async Task JoinChatAsync(TestAccount phone, TestAccount pc, TestAccount other, bool otherIsAway = false)
    {
        byte[] request = await phone.Lifecycle.CreateDirectDeviceRequestAsync(other.Id, pc.DeviceId);
        byte[] welcome = await pc.Lifecycle.AcceptDirectDeviceRequestAsync(other.Id, request);
        await phone.Lifecycle.CompleteDirectDeviceAdmissionAsync(other.Id, welcome);
        if (otherIsAway) await SyncAsync(pc, phone);
        else await SyncAsync(pc, other, phone);
    }

    [Fact]
    public async Task AnInviteCodeLeadsToTheRightPersonOnce()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        string code = await creator.Lifecycle.CreateInviteCodeAsync(7, 1);
        Assert.True(InviteCodeCodec.TryDecode($" {code[..20]}\n{code[20..]} ", out _, out byte[] fingerprint));
        Assert.Equal(Fingerprint(creator), fingerprint);
        Assert.False(InviteCodeCodec.TryDecode((code[0] == 'A' ? 'B' : 'A') + code[1..], out _, out _));
        Assert.False(InviteCodeCodec.TryDecode(code[..^4], out _, out _));

        Assert.Equal(creator.Id, await requester.Lifecycle.ResolveInviteCodeAsync(code));
        Assert.Null(await requester.Lifecycle.ResolveInviteCodeAsync(code));
        string chat = await requester.Lifecycle.OpenChatWithAsync(creator.Id, fingerprint);
        await requester.Lifecycle.SendDirectTextAsync(creator.Id, "found you", expectedChatId: chat);
        await SyncAsync(creator, requester);
        AssertTexts(creator, requester, "found you");
    }

    [Fact]
    public async Task ReconnectingAStoppedChatLetsBothSidesWriteAgain()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        await IntroduceAsync(requester, creator, "hello");
        await SyncAsync(creator, requester);
        string chat = creator.ChatWith(requester)!.Id;
        byte[] group = Convert.FromHexString(chat);
        using (var session = creator.Vault.LoadMlsGroupSession(group)!)
            creator.Vault.RecordReceiveGap(group, session.GroupContext.Epoch, 0, ReceiveGapKind.HandshakeGap,
                0, 0, 1, requiresRejoin: true, isAuthenticated: true, Now);
        var waiting = await creator.Lifecycle.SendDirectTextAsync(requester.Id, "waits");
        Assert.Equal(MessageDeliveryState.WaitingProof, waiting.State);

        Assert.True(await creator.Lifecycle.RepairDirectGroupAsync(requester.Id));

        await SyncAsync(creator, requester);
        await requester.Lifecycle.SendDirectTextAsync(creator.Id, "good");
        await SyncAsync(creator);
        AssertTexts(creator, requester, "hello", "waits", "good");
        AssertTexts(requester, creator, "hello", "waits", "good");
    }

    [Fact]
    public async Task AFirstMessageThatIsTooLongIsNotSent()
    {
        using var service = new ContactServiceFixture();
        var (creator, requester) = await service.CreatePairAsync();
        await using var first = creator;
        await using var second = requester;
        // Fewer characters than the limit, but more bytes.
        var sent = await IntroduceAsync(requester, creator, new string('\u00e9', AuthenticatedAppEvent.MaxBodyUtf8Bytes / 2 + 1));
        Assert.Equal(MessageDeliveryState.Failed, sent.State);
        Assert.Contains("too long", sent.ErrorMessage);
        Assert.Empty(requester.ChatWith(creator)!.Messages);
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static async Task<SendOutcome> IntroduceAsync(TestAccount from, TestAccount to, string text)
    {
        string chat = await from.Lifecycle.OpenChatWithAsync(to.Id, Fingerprint(to));
        return await from.Lifecycle.SendDirectTextAsync(to.Id, text, expectedChatId: chat);
    }

    private static byte[] Fingerprint(TestAccount account) => RecoveryKeyCodec.ComputeRootFingerprint(Chain(account).RecoveryPublicKey);

    private static ControlChainState Chain(TestAccount account) => ControlChainState.ReplayLog(account.Vault.LoadControlLog());

    // Swaps in a request with another lifetime, as if it had been made at another time.
    private static void StageRequest(TestAccount from, TestAccount to, long expires)
    {
        var state = from.Vault.LoadAccountState()!;
        using var package = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020, MlsCredential.Basic(state.OwnDeviceId),
            state.MlsSigningPrivateSeed, state.MlsSigningPublicKey, checked((ulong)(Now - 3600)), checked((ulong)(Now + 3600)));
        var waiting = from.Vault.LoadOutgoingIntroduction(to.Id)!;
        from.Vault.StageDirectRequest(to.Id, DirectConversationHandshake.CreateRequest(ContactServiceFixture.Origin, Chain(from), Chain(to),
            state.OwnDeviceId, state.MlsSigningPrivateSeed, package, expires), package);
        if (expires < Now) from.Vault.SaveOutgoingIntroduction(to.Id, waiting);
    }

    private static void MakeDue(TestAccount from, TestAccount to)
    {
        if (from.Vault.LoadOutgoingIntroduction(to.Id) is { } waiting)
            from.Vault.SaveOutgoingIntroduction(to.Id, waiting with { RetryAtUnixSeconds = 0 });
    }

    private static async Task<TestAccount> JoinedPhoneAsync(ContactServiceFixture service, TestAccount pc, TestAccount other)
    {
        await IntroduceAsync(other, pc, "hello");
        await SyncAsync(pc, other);
        var phone = await LinkAsync(service, pc);
        await phone.Lifecycle.OpenChatWithAsync(other.Id, Fingerprint(other));
        await JoinChatAsync(phone, pc, other);
        await SyncAsync(phone, other, pc);
        return phone;
    }

    private static Task SyncOnceAsync(TestAccount account) => account.Lifecycle.SyncDirectInboxesAsync();

    // A few alternating passes, enough for a request, its reply and the queued text.
    private static async Task SyncAsync(params TestAccount[] accounts)
    {
        for (int round = 0; round < 3; round++)
            foreach (var account in accounts) await SyncOnceAsync(account);
    }

    private static void AssertTexts(TestAccount account, TestAccount peer, params string[] texts) =>
        Assert.Equal(texts, account.ChatWith(peer)?.Messages.Select(m => m.Body) ?? []);
}
