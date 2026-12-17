using System.Security.Cryptography;
using Yinwyr.Core.Storage;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class ConversationDeletionTests
{
    [Fact]
    public void DeletionClearsLocalContentAndDraftsWhilePreservingPendingDeliveryAndSuppression()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-chat-delete-");
        byte[] key = RandomNumberGenerator.GetBytes(32), peer = RandomNumberGenerator.GetBytes(32);
        byte[] group = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
            vault.EnsureConversation(new StoredConversation("chat", peer, group, true, false, false, 1));
            vault.SaveDraft("chat", "local draft", 1);
            vault.StageTextAttachment(group, new string('x', 9000), chatId: "chat");
            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                        body_text,delivery_state,created_at) VALUES('sent','chat',$peer,$device,1,'text','sent text',0,1),
                        ('queued','chat',$peer,$device,2,'text','queued text',0,2);
                    INSERT INTO outbox_attempts(attempt_id,event_id,group_id,target_device_id,delivery_id,sealed_bytes,
                        payload_digest,attempt_count,next_retry_at,status)
                        VALUES('attempt','queued',$group,$device,$delivery,$sealed,$digest,0,1,'Sealed');
                    """;
                cmd.Parameters.AddWithValue("$peer", peer);
                cmd.Parameters.AddWithValue("$device", new byte[16]);
                cmd.Parameters.AddWithValue("$group", group);
                cmd.Parameters.AddWithValue("$delivery", new byte[16]);
                cmd.Parameters.AddWithValue("$sealed", new byte[16]);
                cmd.Parameters.AddWithValue("$digest", new byte[48]);
                cmd.ExecuteNonQuery();
            });
            Assert.True(vault.DeleteLocalConversation("chat", 10));
            Assert.Empty(vault.BuildWorkspaceSnapshot(false, true).Conversations);
            Assert.False(vault.WriteDraft("chat", "stale", 11, "local draft"));
            Assert.False(vault.ReopenLocalConversationForPeer(new byte[32]));
            Assert.True(vault.ReopenLocalConversationForPeer(peer));
            var chat = Assert.Single(vault.BuildWorkspaceSnapshot(false, true).Conversations);
            Assert.Empty(chat.Messages);
            Assert.Empty(chat.Draft);
            Assert.Null(chat.AttachmentDraft);
            vault.RunRead(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM deleted_suppression;";
                Assert.Equal(2L, cmd.ExecuteScalar());
                cmd.CommandText = "SELECT body_text FROM events WHERE event_id='queued';";
                Assert.Equal("", cmd.ExecuteScalar());
                cmd.CommandText = "SELECT COUNT(*) FROM events WHERE event_id='sent';";
                Assert.Equal(0L, cmd.ExecuteScalar());
                cmd.CommandText = "SELECT COUNT(*) FROM outbox_attempts WHERE event_id='queued' AND status='Sealed';";
                Assert.Equal(1L, cmd.ExecuteScalar());
                cmd.CommandText = "SELECT COUNT(*) FROM staged_attachments;";
                Assert.Equal(0L, cmd.ExecuteScalar());
                return true;
            });
        }
        finally { CryptographicOperations.ZeroMemory(key); directory.Delete(true); }
    }
}
