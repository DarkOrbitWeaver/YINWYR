using System.Security.Cryptography;
using Yinwyr.Core.Storage;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class GroupRosterTests
{
    [Fact]
    public async Task AddingMembersCannotExceedTheGroupPayloadLimit()
    {
        using var service = new ContactServiceFixture();
        await using var me = await service.CreateAccountAsync("mira");
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        byte[][] members = Enumerable.Range(0, 255).Select(_ => RandomNumberGenerator.GetBytes(32)).ToArray();
        string chat = me.Vault.CreateLocalGroup("Trip", members, now);
        Assert.Equal(EncryptedVault.MaxGroupMembers, me.Vault.LoadGroupMembers(chat).Count);
        long revision = me.Vault.LoadGroupMeta(chat)!.Revision;
        int added = me.Vault.AddLocalGroupMembers(chat, [RandomNumberGenerator.GetBytes(32)], now);
        Assert.Equal(0, added);
        Assert.Equal(EncryptedVault.MaxGroupMembers, me.Vault.LoadGroupMembers(chat).Count);
        Assert.Equal(revision, me.Vault.LoadGroupMeta(chat)!.Revision);
    }

    [Fact]
    public async Task SoleAdminLeavePromotesAndNotifiesARemainingMember()
    {
        using var service = new ContactServiceFixture();
        await using var me = await service.CreateAccountAsync("mira");
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        byte[] other = RandomNumberGenerator.GetBytes(32);
        string chat = me.Vault.CreateLocalGroup("Trip", [other], now);
        Assert.True(me.Vault.LoadGroupMembers(chat).Single(m => m.AccountId.AsSpan().SequenceEqual(me.Id)).IsAdmin);
        Assert.True(me.Vault.LeaveLocalGroup(chat, now));
        Assert.Null(me.Vault.LoadGroupMeta(chat));
        Assert.DoesNotContain(me.Vault.BuildWorkspaceSnapshot(false, false).Conversations, c => c.Id == chat);
        var notice = Assert.Single(me.Vault.LoadDuePendingGroupSends(now));
        var payload = Yinwyr.Core.Messaging.GroupMetaPayload.Decode(notice.Payload);
        Assert.Equal(other, Assert.Single(payload.MemberIds));
        Assert.Equal(other, Assert.Single(payload.AdminIds));
        Assert.DoesNotContain(me.Id, payload.MemberIds);
    }

    [Fact]
    public void CurrentSchemaVaultGetsGroupLeaveTombstoneTableOnReopen()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".vault");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                vault.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "DROP TABLE group_leave_tombstones;";
                    cmd.ExecuteNonQuery();
                });
            }
            using (var vault = EncryptedVault.OpenExisting(path, key))
            {
                Assert.Equal(1, vault.RunRead(conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='group_leave_tombstones';";
                    return Convert.ToInt32(cmd.ExecuteScalar());
                }));
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SameRevisionLeaveAndAdminRemovalSurviveEitherArrivalOrder(bool leaveFirst)
    {
        using var service = new ContactServiceFixture();
        await using var me = await service.CreateAccountAsync("mira");
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        byte[] group = RandomNumberGenerator.GetBytes(32), admin = RandomNumberGenerator.GetBytes(32),
            leaver = RandomNumberGenerator.GetBytes(32), removed = RandomNumberGenerator.GetBytes(32);
        string chat = Convert.ToHexString(group);
        Assert.True(me.Vault.UpsertRemoteGroupMeta(group, "Trip", 3, [admin, me.Id, leaver, removed], [admin], admin, now));
        if (leaveFirst)
        {
            Assert.True(me.Vault.UpsertRemoteGroupMeta(group, "Trip", 4, [admin, me.Id, removed], [admin], leaver, now));
            Assert.True(me.Vault.UpsertRemoteGroupMeta(group, "Trip", 4, [admin, me.Id, leaver], [admin], admin, now));
        }
        else
        {
            Assert.True(me.Vault.UpsertRemoteGroupMeta(group, "Trip", 4, [admin, me.Id, leaver], [admin], admin, now));
            Assert.True(me.Vault.UpsertRemoteGroupMeta(group, "Trip", 4, [admin, me.Id, removed], [admin], leaver, now));
        }
        Assert.False(me.Vault.IsGroupMember(chat, leaver));
        Assert.False(me.Vault.IsGroupMember(chat, removed));
        Assert.True(me.Vault.UpsertRemoteGroupMeta(group, "Trip", 5, [admin, me.Id, leaver], [admin], admin, now));
        Assert.True(me.Vault.IsGroupMember(chat, leaver));
    }
}
