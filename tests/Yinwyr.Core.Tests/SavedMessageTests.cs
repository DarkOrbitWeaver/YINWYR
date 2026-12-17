using System.Security.Cryptography;
using Yinwyr.Core.Storage;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class SavedMessageTests
{
    [Fact]
    public void SavedReferencesAreScopedPersistentAndRemovedWhenContentIsWithdrawn()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-saved-");
        byte[] key = RandomNumberGenerator.GetBytes(32), peer = RandomNumberGenerator.GetBytes(32);
        string path = Path.Combine(directory.FullName, "vault.db");
        try
        {
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                vault.UpsertContact(new StoredContact(peer, new byte[32], "handle", "Profile", FriendTrustState.Verified, null, null, "fp", null, 1));
                vault.EnsureConversation(new StoredConversation("chat", peer, new byte[32], false, false, false, 1));
                vault.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                            body_text,delivery_state,created_at,expires_at) VALUES
                            ('one','chat',$peer,$device,1,'text','original',0,1,NULL),
                            ('expiring','chat',$peer,$device,2,'text','temporary',0,2,10);
                        """;
                    cmd.Parameters.AddWithValue("$peer", peer);
                    cmd.Parameters.AddWithValue("$device", new byte[16]);
                    cmd.ExecuteNonQuery();
                });
                Assert.False(vault.SetMessageSaved("other", "one", true, 3));
                Assert.False(vault.SetMessageSaved("chat", "expiring", true, 3));
                Assert.True(vault.SetMessageSaved("chat", "one", true, 3));
                Assert.True(vault.SetMessageSaved("chat", "one", true, 4));
            }
            using (var vault = EncryptedVault.OpenExisting(path, key))
            {
                var saved = Assert.Single(vault.ReadSavedMessages(0, 50));
                Assert.Equal("original", saved.Preview);
                Assert.True(vault.BuildWorkspaceSnapshot(false, true).Conversations.Single().Messages.Single(m => m.Id == "one").IsSaved);
                vault.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "UPDATE events SET is_withdrawn=1,body_text='' WHERE event_id='one';";
                    cmd.ExecuteNonQuery();
                });
                Assert.Empty(vault.ReadSavedMessages(0, 50));
                Assert.False(vault.SetMessageSaved("chat", "one", true, 5));
            }
        }
        finally { CryptographicOperations.ZeroMemory(key); directory.Delete(true); }
    }
}
