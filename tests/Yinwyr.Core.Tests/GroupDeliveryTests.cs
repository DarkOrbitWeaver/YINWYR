using System.Security.Cryptography;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;
using Xunit;
using static Yinwyr.Core.Tests.ContactServiceFixture;

namespace Yinwyr.Core.Tests;

public sealed class GroupDeliveryTests
{
    [Fact]
    public async Task AGroupTextWaitsUntilEachDeviceOfAPersonAcceptsIt()
    {
        using var service = new ContactServiceFixture();
        await using var alice = await service.CreateAccountAsync("alice");
        await using var pc = await service.CreateAccountAsync("bob");
        // Bob offers the KeyPackages that a first message may need.
        await SyncAsync(pc);
        await alice.Lifecycle.OpenChatWithAsync(pc.Id, RecoveryKeyCodec.ComputeRootFingerprint(
            ControlChainState.ReplayLog(pc.Vault.LoadControlLog()).RecoveryPublicKey));
        await alice.Lifecycle.SendDirectTextAsync(pc.Id, "hello");
        await SyncAsync(alice, pc);
        await using var phone = await service.LinkDeviceAsync(pc);
        for (int i = 0; i < 3; i++)
            foreach (var device in new[] { pc, phone }) await device.Lifecycle.SynchronizeSiblingGrantsAsync();
        await phone.Lifecycle.OpenChatWithAsync(alice.Id, RecoveryKeyCodec.ComputeRootFingerprint(
            ControlChainState.ReplayLog(alice.Vault.LoadControlLog()).RecoveryPublicKey));
        byte[] request = await phone.Lifecycle.CreateDirectDeviceRequestAsync(alice.Id, pc.DeviceId);
        await phone.Lifecycle.CompleteDirectDeviceAdmissionAsync(alice.Id,
            await pc.Lifecycle.AcceptDirectDeviceRequestAsync(alice.Id, request));
        await SyncAsync(pc, alice, phone);

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string group = alice.Vault.CreateLocalGroup("Trip", [pc.Id], now);
        alice.Vault.QueueLocalGroupTextMessage(group, "Meet at six", null, now);
        service.RefusesPutTo = [phone.DeviceId];
        await alice.Lifecycle.FlushPendingGroupSendsAsync();

        Assert.Equal(MessageDeliveryState.Queued, ReadDelivery(alice.Vault, "Meet at six"));
        Assert.Single(alice.Vault.LoadDuePendingGroupSends(now + 3600));

        service.RefusesPutTo = [];
        MakeDue(alice.Vault);
        await alice.Lifecycle.FlushPendingGroupSendsAsync();
        Assert.Equal(MessageDeliveryState.Sent, ReadDelivery(alice.Vault, "Meet at six"));
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("add")]
    [InlineData("rename")]
    public async Task AGroupChangeIsQueuedTogetherWithTheLocalChange(string change)
    {
        using var service = new ContactServiceFixture();
        await using var me = await service.CreateAccountAsync("mira");
        byte[] stays = RandomNumberGenerator.GetBytes(32), other = RandomNumberGenerator.GetBytes(32);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string chat = me.Vault.CreateLocalGroup("Trip", change == "add" ? [stays] : [stays, other], now);
        Assert.Empty(me.Vault.LoadDuePendingGroupSends(now));

        if (change == "remove") Assert.True(me.Vault.RemoveLocalGroupMember(chat, other, now));
        else if (change == "add") Assert.Equal(1, me.Vault.AddLocalGroupMembers(chat, [other], now));
        else Assert.True(me.Vault.RenameLocalGroup(chat, "Trip 2", now));

        var waiting = me.Vault.LoadDuePendingGroupSends(now);
        Assert.Equal(2, waiting.Count);
        foreach (byte[] target in new[] { stays, other })
        {
            var notice = Assert.Single(waiting, w => w.TargetAccountId.AsSpan().SequenceEqual(target));
            Assert.Equal((int)ApplicationEventKind.GroupMeta, notice.EventKind);
            var roster = GroupMetaPayload.Decode(notice.Payload);
            Assert.Equal(2, roster.Revision);
            Assert.Equal(change != "remove", roster.MemberIds.Any(m => m.AsSpan().SequenceEqual(other)));
        }

        // A newer change replaces the snapshot that is still waiting.
        Assert.True(me.Vault.RenameLocalGroup(chat, "Trip 3", now));
        Assert.Equal(3, GroupMetaPayload.Decode(Assert.Single(me.Vault.LoadDuePendingGroupSends(now),
            w => w.TargetAccountId.AsSpan().SequenceEqual(stays)).Payload).Revision);
    }

    private static async Task SyncAsync(params TestAccount[] accounts)
    {
        for (int round = 0; round < 3; round++)
            foreach (var account in accounts) await account.Lifecycle.SyncDirectInboxesAsync();
    }

    private static void MakeDue(EncryptedVault vault) => vault.RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE pending_group_sends SET next_retry_at = 0;";
        cmd.ExecuteNonQuery();
    });

    private static MessageDeliveryState ReadDelivery(EncryptedVault vault, string text) => vault.RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT delivery_state FROM events WHERE body_text = $text;";
        cmd.Parameters.AddWithValue("$text", text);
        return (MessageDeliveryState)Convert.ToInt32(cmd.ExecuteScalar());
    });
}
