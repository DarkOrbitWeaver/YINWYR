using System.Security.Cryptography;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;
using Xunit;
using static Yinwyr.Core.Tests.ContactServiceFixture;

namespace Yinwyr.Core.Tests;

// Regression coverage for group outbox durability: the retry scheduler must see
// pending group work, an exhausted fan-out must settle the visible event, and the
// account-scoped sync pass must drain due group sends without reopening the chat.
public sealed class GroupRetrySchedulingTests
{
    [Fact]
    public async Task GroupOnlyWorkIsVisibleToTheRetryScheduler()
    {
        using var service = new ContactServiceFixture();
        await using var me = await service.CreateAccountAsync("mira");
        byte[] other = RandomNumberGenerator.GetBytes(32);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string chat = me.Vault.CreateLocalGroup("Trip", [other], now);

        // Isolate group work from every other retry source the scheduler unions in.
        me.Vault.RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                DELETE FROM pending_text_sends; DELETE FROM pending_attachment_sends;
                DELETE FROM outbox_attempts; DELETE FROM outgoing_introductions;
                DELETE FROM owner_sync_outbox; UPDATE local_profile SET profile_retry_at=NULL;
                """;
            cmd.ExecuteNonQuery();
        });
        Assert.False(me.Vault.HasPendingOutbound(chat));
        Assert.Null(me.Vault.GetEarliestPendingRetryUnixSeconds(now));

        me.Vault.QueueLocalGroupTextMessage(chat, "Meet at six", null, now);
        Assert.True(me.Vault.HasPendingOutbound(chat));
        // Before the fix this returned null: group sends were invisible to the loop.
        long? visible = me.Vault.GetEarliestPendingRetryUnixSeconds(now);
        Assert.NotNull(visible);

        var rows = me.Vault.LoadDuePendingGroupSends(now + 1_000_000);
        Assert.NotEmpty(rows);
        // Rescheduling pushes every row's due time out; the scheduler must follow it.
        foreach (var row in rows) me.Vault.ReschedulePendingGroupSend(row.QueueId, row.Attempts, now);
        long? after = me.Vault.GetEarliestPendingRetryUnixSeconds(now);
        Assert.NotNull(after);
        Assert.True(after!.Value > visible!.Value);
        Assert.Empty(me.Vault.LoadDuePendingGroupSends(now));

        foreach (var row in rows) me.Vault.DeletePendingGroupSend(row.QueueId);
        Assert.False(me.Vault.HasPendingOutbound(chat));
        Assert.Null(me.Vault.GetEarliestPendingRetryUnixSeconds(now));
    }

    [Fact]
    public async Task ExhaustedGroupSendSettlesTheEventInsteadOfDroppingIt()
    {
        using var service = new ContactServiceFixture();
        await using var me = await service.CreateAccountAsync("nadia");
        byte[] other = RandomNumberGenerator.GetBytes(32);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string chat = me.Vault.CreateLocalGroup("Trip", [other], now);
        me.Vault.QueueLocalGroupTextMessage(chat, "Last try", null, now);
        Assert.Equal(MessageDeliveryState.Queued, ReadDelivery(me.Vault, "Last try"));

        var due = me.Vault.LoadDuePendingGroupSends(now);
        Assert.Single(due);
        // Drive the defensive exhaustion branch directly: attempts already at the cap.
        me.Vault.ReschedulePendingGroupSend(due[0].QueueId, EncryptedVault.MaxPendingGroupSendAttempts, now);

        Assert.Empty(me.Vault.LoadDuePendingGroupSends(now + 1_000_000));
        // The work is gone, but the visible event must be settled, never left Queued.
        Assert.Equal(MessageDeliveryState.Uncertain, ReadDelivery(me.Vault, "Last try"));
        Assert.False(me.Vault.HasPendingOutbound(chat));
    }

    [Fact]
    public async Task ASyncPassDrainsDueGroupOutboxWork()
    {
        using var service = new ContactServiceFixture();
        await using var alice = await service.CreateAccountAsync("alice");
        await using var pc = await service.CreateAccountAsync("bob");
        await SyncAsync(pc);
        await alice.Lifecycle.OpenChatWithAsync(pc.Id, RecoveryKeyCodec.ComputeRootFingerprint(
            ControlChainState.ReplayLog(pc.Vault.LoadControlLog()).RecoveryPublicKey));
        await alice.Lifecycle.SendDirectTextAsync(pc.Id, "hello");
        await SyncAsync(alice, pc);

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string group = alice.Vault.CreateLocalGroup("Trip", [pc.Id], now);
        alice.Vault.QueueLocalGroupTextMessage(group, "Meet at six", null, now);

        service.RefusesPutTo = [pc.DeviceId];
        await alice.Lifecycle.FlushPendingGroupSendsAsync();
        Assert.Equal(MessageDeliveryState.Queued, ReadDelivery(alice.Vault, "Meet at six"));

        service.RefusesPutTo = [];
        MakeDue(alice.Vault);
        // No explicit group flush here: the account-scoped sync pass must drain it.
        await alice.Lifecycle.SyncDirectInboxesAsync();
        Assert.Equal(MessageDeliveryState.Sent, ReadDelivery(alice.Vault, "Meet at six"));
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
