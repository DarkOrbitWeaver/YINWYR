using System.Security.Cryptography;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class GroupAuthorizationTests
{
    [Fact]
    public void OutsidersCannotRewriteGroupsOrInjectIntoDirectChats()
    {
        byte[] alice = RandomNumberGenerator.GetBytes(32), mallory = RandomNumberGenerator.GetBytes(32);
        var dir = Directory.CreateTempSubdirectory("yinwyr-group-authz-");
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(dir.FullName, "v.db"), RandomNumberGenerator.GetBytes(32));
            SeedOwnAccount(vault);
            SeedContact(vault, alice, "Alice", "alice");
            SeedContact(vault, mallory, "Mallory", "mallory");
            byte[] own = vault.LoadAccountState()!.AccountId.ToArray();

            byte[] gid = RandomNumberGenerator.GetBytes(32);
            string g = vault.CreateLocalGroup("Mine", [alice], 1000, gid);
            Assert.False(vault.UpsertRemoteGroupMeta(gid, "Owned", 2, [own, alice, mallory], [mallory], mallory, 1001));
            Assert.False(vault.UpsertRemoteGroupMeta(gid, "Owned", 2, [own, alice], [alice], alice, 1001));
            Assert.False(vault.IsGroupMember(g, mallory));

            byte[] direct = PairingCeremony.DeriveCanonicalDirectGroupId(own, alice);
            string d = Convert.ToHexString(direct);
            vault.RunWriteTransaction((conn, tx) =>
            {
                using var c = conn.CreateCommand(); c.Transaction = tx;
                c.CommandText = "INSERT INTO conversations(chat_id,peer_account_id,group_id_hex,is_pinned,is_muted,is_archived,last_activity,conversation_kind,is_hidden_local) VALUES($c,$p,$c,0,0,0,900,$k,0)";
                c.Parameters.AddWithValue("$c", d); c.Parameters.AddWithValue("$p", alice);
                c.Parameters.AddWithValue("$k", (int)ConversationKind.Direct);
                c.ExecuteNonQuery();
            });
            Assert.False(vault.UpsertRemoteGroupMeta(direct, "x", 1, [mallory, own], [mallory], mallory, 1002));
            Assert.False(vault.IsGroupMember(d, mallory));

            // A non-admin may leave, and nothing else.
            Assert.True(vault.UpsertRemoteGroupMeta(gid, "Ignored title", 2, [own], [], alice, 1003));
            Assert.False(vault.IsGroupMember(g, alice));
            Assert.Equal("Mine", vault.LoadGroupMeta(g)!.Title);
        }
        finally { dir.Delete(true); }
    }

    private static void SeedOwnAccount(EncryptedVault vault)
    {
        byte[] aid = RandomNumberGenerator.GetBytes(32);
        byte[] dev = RandomNumberGenerator.GetBytes(16);
        byte[] z32 = new byte[32];
        vault.RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO account_meta(
                    id, account_id, handle, display_name, own_device_id, is_approving_device,
                    service_p256_priv, service_p256_pub, mls_sig_priv, mls_sig_pub,
                    archive_writer_priv, archive_writer_pub, head_digest,
                    hw_recovery_gen, hw_sequence, hw_deletion_floor, hw_witness_ts,
                    is_retired, is_frozen
                ) VALUES (
                    1, $aid, 'owner', 'Owner', $dev, 1,
                    $z, $z, $z, $z,
                    $z, $z, $z,
                    1, 1, 0, 0,
                    0, 0
                );
                """;
            cmd.Parameters.AddWithValue("$aid", aid);
            cmd.Parameters.AddWithValue("$dev", dev);
            cmd.Parameters.AddWithValue("$z", z32);
            cmd.ExecuteNonQuery();
        });
    }

    private static void SeedContact(EncryptedVault vault, byte[] accountId, string displayName, string handle)
    {
        byte[] z32 = new byte[32];
        vault.RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO contacts(
                    account_id, recovery_pub, handle, display_name, trust_state,
                    fingerprint, added_note, is_friend, is_new_person, updated_at
                ) VALUES (
                    $aid, $z, $handle, $name, $trust,
                    '0000', '', 1, 0, 100
                );
                """;
            cmd.Parameters.AddWithValue("$aid", accountId);
            cmd.Parameters.AddWithValue("$handle", handle);
            cmd.Parameters.AddWithValue("$name", displayName);
            cmd.Parameters.AddWithValue("$z", z32);
            cmd.Parameters.AddWithValue("$trust", (int)FriendTrustState.Verified);
            cmd.ExecuteNonQuery();
        });
    }
}
