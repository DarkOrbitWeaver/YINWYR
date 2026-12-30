using System.Security.Cryptography;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;
using Xunit;
using static Yinwyr.Core.Tests.ContactServiceFixture;

namespace Yinwyr.Core.Tests;

public sealed class RemovalAndGroupDeliveryTests
{
    [Fact]
    public async Task AnInterruptedDeviceRemovalCanBeFinishedAfterAnotherAccountChange()
    {
        using var service = new ContactServiceFixture();
        await using var pc = await service.CreateAccountAsync("mira");
        await using var phone = await service.LinkDeviceAsync(pc);
        service.FailPath = "/v1/control";
        await Assert.ThrowsAsync<HttpRequestException>(() => pc.Lifecycle.RevokeDeviceAsync(phone.DeviceId, new PlainKeyProtector()));
        service.FailPath = null;
        await pc.Lifecycle.SetDiscoveryModeAsync(true, new PlainKeyProtector());

        var directory = await pc.Lifecycle.RevokeDeviceAsync(phone.DeviceId, new PlainKeyProtector());

        Assert.DoesNotContain(directory.Chain.ActiveDevices, d => d.DeviceId.AsSpan().SequenceEqual(phone.DeviceId));
        Assert.Equal(1, directory.Chain.DiscoveryMode);
    }

    [Fact]
    public async Task RevokeAllRemovesEveryOtherDeviceWithOneAuthorization()
    {
        using var service = new ContactServiceFixture();
        await using var pc = await service.CreateAccountAsync("mira");
        await using var phone = await service.LinkDeviceAsync(pc);
        await using var tablet = await service.LinkDeviceAsync(pc);

        var counting = new CountingProtector(new PlainKeyProtector());
        var directory = await pc.Lifecycle.RevokeAllOtherDevicesAsync([tablet.DeviceId, phone.DeviceId], counting);

        Assert.Equal(1, counting.AdminUnwraps);
        Assert.Single(directory.Chain.ActiveDevices);
        Assert.Contains(directory.Chain.ActiveDevices,
            d => d.DeviceId.AsSpan().SequenceEqual(pc.DeviceId));
        await Assert.ThrowsAsync<DeviceRemovedException>(() => phone.Lifecycle.SyncDirectInboxesAsync());
        await Assert.ThrowsAsync<DeviceRemovedException>(() => tablet.Lifecycle.SyncPendingDirectInboxesAsync());
    }

    [Fact]
    public async Task RevokeAllRequiresConfirmationAgainWhenAnotherDeviceJoins()
    {
        using var service = new ContactServiceFixture();
        await using var pc = await service.CreateAccountAsync("mira");
        await using var phone = await service.LinkDeviceAsync(pc);
        byte[][] confirmed = [phone.DeviceId];
        await using var tablet = await service.LinkDeviceAsync(pc);
        var counting = new CountingProtector(new PlainKeyProtector());

        var failure = await Assert.ThrowsAsync<PartialDeviceRevocationException>(
            () => pc.Lifecycle.RevokeAllOtherDevicesAsync(confirmed, counting));
        Assert.True(failure.RosterChanged);
        Assert.Equal(0, failure.RemovedCount);
        Assert.Equal(2, failure.RemainingCount);
        Assert.Equal(0, counting.AdminUnwraps);
    }

    [Fact]
    public async Task RevokeAllIsIdempotentWhenNoOtherDeviceIsLinked()
    {
        using var service = new ContactServiceFixture();
        await using var pc = await service.CreateAccountAsync("mira");

        var counting = new CountingProtector(new PlainKeyProtector());
        var directory = await pc.Lifecycle.RevokeAllOtherDevicesAsync([], counting);

        Assert.Equal(0, counting.AdminUnwraps);
        Assert.Single(directory.Chain.ActiveDevices);
    }

    [Fact]
    public async Task LostRemovalReplyUsesTheVerifiedDeviceCount()
    {
        using var service = new ContactServiceFixture();
        await using var pc = await service.CreateAccountAsync("mira");
        await using var phone = await service.LinkDeviceAsync(pc);
        await using var tablet = await service.LinkDeviceAsync(pc);
        service.FailPath = "/v1/control";
        service.FailAfterStore = true;

        var result = await Assert.ThrowsAsync<PartialDeviceRevocationException>(
            () => pc.Lifecycle.RevokeAllOtherDevicesAsync([phone.DeviceId, tablet.DeviceId], new PlainKeyProtector()));
        Assert.Equal(1, result.RemovedCount);
        Assert.Equal(1, result.RemainingCount);
        Assert.False(result.RosterChanged);
    }

    [Fact]
    public async Task RevokeAllReportsPartialProgressAndResumes()
    {
        using var service = new ContactServiceFixture();
        await using var pc = await service.CreateAccountAsync("mira");
        await using var phone = await service.LinkDeviceAsync(pc);
        await using var tablet = await service.LinkDeviceAsync(pc);

        // The first removal's control submit fails. Its signed record is saved
        // as pending, so the confirming directory still lists every device.
        service.FailPath = "/v1/control";
        var failed = await Assert.ThrowsAsync<PartialDeviceRevocationException>(
            () => pc.Lifecycle.RevokeAllOtherDevicesAsync([phone.DeviceId, tablet.DeviceId], new PlainKeyProtector()));
        Assert.Equal(0, failed.RemovedCount);
        Assert.Equal(2, failed.TotalCount);
        Assert.Equal(2, failed.RemainingCount);
        Assert.False(failed.RosterChanged);

        service.FailPath = null;
        var directory = await pc.Lifecycle.RevokeAllOtherDevicesAsync([phone.DeviceId, tablet.DeviceId], new PlainKeyProtector());

        Assert.Single(directory.Chain.ActiveDevices);
        Assert.Contains(directory.Chain.ActiveDevices,
            d => d.DeviceId.AsSpan().SequenceEqual(pc.DeviceId));
    }

    [Fact]
    public async Task AGroupMessageIsQueuedForEveryoneWhenAMemberCannotBeChecked()
    {
        using var service = new ContactServiceFixture();
        await using var mira = await service.CreateAccountAsync("mira");
        await using var jonas = await service.CreateAccountAsync("jonas");
        await using var lena = await service.CreateAccountAsync("lena");
        await mira.Lifecycle.OpenChatWithAsync(jonas.Id, Fingerprint(jonas));
        await mira.Lifecycle.OpenChatWithAsync(lena.Id, Fingerprint(lena));
        string chat = mira.Vault.CreateLocalGroup("Trip", [jonas.Id, lena.Id], Now);

        service.WitnessRefuses = [jonas.Id];
        await mira.Lifecycle.BroadcastGroupMessageAsync(chat, "0123456789abcdef0123456789abcdef", "hello", null, Now);

        var waiting = mira.Vault.LoadDuePendingGroupSends(Now + 60);
        Assert.Contains(waiting, w => w.TargetAccountId.AsSpan().SequenceEqual(jonas.Id));
        Assert.Contains(waiting, w => w.TargetAccountId.AsSpan().SequenceEqual(lena.Id));
    }

    [Fact]
    public async Task AGroupMessageIsQueuedWhenOurOwnDirectoryCannotBeChecked()
    {
        using var service = new ContactServiceFixture();
        await using var mira = await service.CreateAccountAsync("mira");
        await using var jonas = await service.CreateAccountAsync("jonas");
        await mira.Lifecycle.OpenChatWithAsync(jonas.Id, Fingerprint(jonas));
        string chat = mira.Vault.CreateLocalGroup("Trip", [jonas.Id], Now);

        service.WitnessRefuses = [mira.Id];
        await mira.Lifecycle.BroadcastGroupMessageAsync(chat, "0123456789abcdef0123456789abcdef", "hello", null, Now);
        Assert.Single(mira.Vault.LoadDuePendingGroupSends(Now + 60));
        Assert.Equal(0, await mira.Lifecycle.FlushPendingGroupSendsAsync());
        Assert.Single(mira.Vault.LoadDuePendingGroupSends(Now + 3600));
    }

    [Fact]
    public async Task AnAdminRemovalAppliesAfterAnotherMemberLeftAtTheSameRevision()
    {
        using var service = new ContactServiceFixture();
        await using var me = await service.CreateAccountAsync("mira");
        byte[] group = Bytes(), admin = Bytes(), leaver = Bytes(), removed = Bytes();
        string chat = Convert.ToHexString(group);
        Assert.True(me.Vault.UpsertRemoteGroupMeta(group, "Trip", 3, [admin, me.Id, leaver, removed], [admin], admin, Now));
        Assert.True(me.Vault.UpsertRemoteGroupMeta(group, "Trip", 4, [admin, me.Id, removed], [admin], leaver, Now));
        Assert.False(me.Vault.IsGroupMember(chat, leaver));

        Assert.True(me.Vault.UpsertRemoteGroupMeta(group, "Trip", 4, [admin, me.Id, leaver], [admin], admin, Now));

        Assert.False(me.Vault.IsGroupMember(chat, removed));
    }

    [Fact]
    public async Task ALeaveAppliesAfterAnAdminChangeAtTheSameRevisionButNotAfterANewerOne()
    {
        using var service = new ContactServiceFixture();
        await using var me = await service.CreateAccountAsync("mira");
        byte[] group = Bytes(), admin = Bytes(), leaver = Bytes(), removed = Bytes();
        string chat = Convert.ToHexString(group);
        Assert.True(me.Vault.UpsertRemoteGroupMeta(group, "Trip", 3, [admin, me.Id, leaver, removed], [admin], admin, Now));
        Assert.True(me.Vault.UpsertRemoteGroupMeta(group, "Trip", 4, [admin, me.Id, leaver], [admin], admin, Now));

        Assert.True(me.Vault.UpsertRemoteGroupMeta(group, "Trip", 4, [admin, me.Id, removed], [admin], leaver, Now));
        Assert.False(me.Vault.IsGroupMember(chat, leaver));
        Assert.False(me.Vault.IsGroupMember(chat, removed));

        Assert.True(me.Vault.UpsertRemoteGroupMeta(group, "Trip", 6, [admin, me.Id, leaver], [admin], admin, Now));
        Assert.False(me.Vault.UpsertRemoteGroupMeta(group, "Trip", 5, [admin, me.Id], [admin], leaver, Now));
        Assert.True(me.Vault.IsGroupMember(chat, leaver));
    }

    [Fact]
    public async Task AnOfflineLeaveKeepsItsNoticeAndDropsQueuedMessages()
    {
        using var service = new ContactServiceFixture();
        await using var me = await service.CreateAccountAsync("mira");
        byte[] group = Bytes(), admin = Bytes();
        string chat = Convert.ToHexString(group);
        long now = Now;
        Assert.True(me.Vault.UpsertRemoteGroupMeta(group, "Trip", 3, [admin, me.Id], [admin], admin, now));
        me.Vault.QueueLocalGroupTextMessage(chat, "Still in my drafts", null, now);

        Assert.True(me.Vault.LeaveLocalGroup(chat, now));
        Assert.False(me.Vault.LeaveLocalGroup(chat, now));

        var notice = Assert.Single(me.Vault.LoadDuePendingGroupSends(now + 60));
        Assert.Equal((int)ApplicationEventKind.GroupMeta, notice.EventKind);
        Assert.Equal(admin, notice.TargetAccountId);
        var roster = GroupMetaPayload.Decode(notice.Payload);
        Assert.Equal(4, roster.Revision);
        Assert.Equal(admin, Assert.Single(roster.MemberIds));
    }

    [Fact]
    public async Task GroupQueueClearsOnlyTheSubmittedDraftRevision()
    {
        using var service = new ContactServiceFixture();
        await using var me = await service.CreateAccountAsync("mira");
        string chat = me.Vault.CreateLocalGroup("Trip", [Bytes()], Now);
        long first = me.Vault.SaveDraftRevision(chat, "First", Now);
        long next = me.Vault.SaveDraftRevision(chat, "Second", Now);
        ConversationEntry ReadChat() => Assert.Single(me.Vault
            .BuildWorkspaceSnapshot(isOnline: false, hasMissingProof: false).Conversations, c => c.Id == chat);

        me.Vault.QueueLocalGroupTextMessage(chat, "First", null, Now, first);
        Assert.Equal("Second", ReadChat().Draft);

        me.Vault.QueueLocalGroupTextMessage(chat, "Second", null, Now, next);
        Assert.Empty(ReadChat().Draft);
        Assert.Equal(2, me.Vault.LoadDuePendingGroupSends(Now).Count);
    }

    [Fact]
    public async Task GroupMessagesRequireRelayAcceptanceForEveryRecipient()
    {
        using var service = new ContactServiceFixture();
        await using var me = await service.CreateAccountAsync("mira");
        string chat = me.Vault.CreateLocalGroup("Trip", [Bytes(), Bytes()], Now);
        long now = Now;

        me.Vault.QueueLocalGroupTextMessage(chat, "First", null, now);
        var sending = me.Vault.LoadDuePendingGroupSends(now);
        Assert.Equal(2, sending.Count);
        Assert.Equal(MessageDeliveryState.Queued, ReadDelivery(me.Vault, "First"));
        me.Vault.CompletePendingGroupSend(sending[0], accepted: true);
        Assert.Equal(MessageDeliveryState.Queued, ReadDelivery(me.Vault, "First"));
        me.Vault.CompletePendingGroupSend(sending[1], accepted: true);
        Assert.Equal(MessageDeliveryState.Sent, ReadDelivery(me.Vault, "First"));

        me.Vault.QueueLocalGroupTextMessage(chat, "Second", null, now);
        sending = me.Vault.LoadDuePendingGroupSends(now);
        me.Vault.CompletePendingGroupSend(sending[0], accepted: false);
        me.Vault.CompletePendingGroupSend(sending[1], accepted: true);
        Assert.Equal(MessageDeliveryState.Uncertain, ReadDelivery(me.Vault, "Second"));
    }

    private static MessageDeliveryState ReadDelivery(EncryptedVault vault, string text) => vault.RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT delivery_state FROM events WHERE body_text = $text;";
        cmd.Parameters.AddWithValue("$text", text);
        return (MessageDeliveryState)Convert.ToInt32(cmd.ExecuteScalar());
    });

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static byte[] Bytes() => RandomNumberGenerator.GetBytes(32);

    private static byte[] Fingerprint(TestAccount account) =>
        RecoveryKeyCodec.ComputeRootFingerprint(ControlChainState.ReplayLog(account.Vault.LoadControlLog()).RecoveryPublicKey);
}

// Counts administrator unwraps so a revoke-all can be checked for exactly one
// authorization. Everything else forwards to the wrapped protector.
internal sealed class CountingProtector(IVaultKeyProtector inner) : IVaultKeyProtector
{
    public int AdminUnwraps { get; private set; }

    public PlatformQualificationReport ProbeQualification() => inner.ProbeQualification();

    public Task<byte[]> WrapAsync(byte[] secretKey, byte[] purposeContext, CancellationToken ct) =>
        inner.WrapAsync(secretKey, purposeContext, ct);

    public async Task<byte[]> UnwrapAsync(byte[] wrappedBlob, byte[] purposeContext, CancellationToken ct)
    {
        if (purposeContext.AsSpan().StartsWith("yinwyr-admin-v1"u8)) AdminUnwraps++;
        return await inner.UnwrapAsync(wrappedBlob, purposeContext, ct).ConfigureAwait(false);
    }

    public Task DestroyAsync(CancellationToken ct = default) => inner.DestroyAsync(ct);
}
