using System.Security.Cryptography;
using Yinwyr.Core.Storage;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class ConversationDeletionTests
{
    [Fact]
    public void MixedDeletionChecksEveryTargetAndKeepsTheGroup()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-bulk-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
            var direct = ("direct", ConversationKind.Direct);
            var group = ("group", ConversationKind.Group);
            var saved = ("saved", ConversationKind.SavedMessages);
            foreach (var (id, kind) in new[] { direct, group, saved })
                vault.EnsureConversation(new StoredConversation(id, RandomNumberGenerator.GetBytes(32),
                    RandomNumberGenerator.GetBytes(32), false, false, false, 1, kind));
            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                        body_text,delivery_state,created_at)
                    SELECT chat_id, chat_id, peer_account_id, zeroblob(16), 1, 'text', 'example', 0, 1 FROM conversations;
                    """;
                cmd.ExecuteNonQuery();
            });
            Assert.False(vault.DeleteLocalChats([direct, saved], 2));
            Assert.False(vault.DeleteLocalChats([direct, ("group", ConversationKind.Direct)], 2));
            Assert.False(vault.DeleteLocalChats([direct, direct], 2));
            Assert.NotNull(vault.LoadConversation("direct"));
            Assert.True(vault.DeleteLocalChats([direct, group], 3));
            Assert.Null(vault.LoadConversation("direct"));
            Assert.Equal(ConversationKind.Group, vault.LoadConversation("group")!.Kind);
            Assert.NotNull(vault.LoadConversation("saved"));
            vault.RunRead(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT chat_id FROM events WHERE is_deleted_local=0;";
                using var reader = cmd.ExecuteReader();
                Assert.True(reader.Read());
                Assert.Equal("saved", reader.GetString(0));
                Assert.False(reader.Read());
                return true;
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void SelectedDeletionIsAtomicAndScopedToOneConversation()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-selection-");
        byte[] key = RandomNumberGenerator.GetBytes(32), peer = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
            vault.EnsureConversation(new StoredConversation("chat", peer, RandomNumberGenerator.GetBytes(32), true, false, false, 1));
            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                        body_text,delivery_state,created_at) VALUES('first','chat',$peer,$device,1,'text','one',0,1),
                        ('second','chat',$peer,$device,2,'text','two',0,2),('other','elsewhere',$peer,$device,3,'text','three',0,3);
                    """;
                cmd.Parameters.AddWithValue("$peer", peer);
                cmd.Parameters.AddWithValue("$device", new byte[16]);
                cmd.ExecuteNonQuery();
            });
            Assert.False(vault.DeleteLocalMessages("chat", ["first", "other"], 10));
            Assert.False(vault.DeleteLocalMessages("chat", ["first", "first"], 10));
            Assert.Equal(2, vault.BuildWorkspaceSnapshot(false, true).Conversations.Single().Messages.Count);
            Assert.True(vault.DeleteLocalMessages("chat", ["first", "second"], 11));
            Assert.Empty(vault.BuildWorkspaceSnapshot(false, true).Conversations.Single().Messages);
            vault.RunRead(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM deleted_suppression WHERE chat_id='chat';";
                Assert.Equal(2L, cmd.ExecuteScalar());
                cmd.CommandText = "SELECT body_text FROM events WHERE event_id='other';";
                Assert.Equal("three", cmd.ExecuteScalar());
                return true;
            });
        }
        finally { CryptographicOperations.ZeroMemory(key); directory.Delete(true); }
    }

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
                    INSERT INTO staged_attachments(id,group_id,byte_count,file_name,file_kind,caption,is_pasted_text,is_forward)
                        VALUES($pendingAttachment,$group,16,'waiting.png',1,NULL,0,0);
                    INSERT INTO pending_attachment_sends(event_id,chat_id,peer_account_id,attachment_id,created_at,logical_seq,delivery_state,reason)
                        VALUES('pending-photo','chat',$peer,$pendingAttachment,3,4,0,NULL);
                    INSERT INTO pending_text_sends(event_id,chat_id,peer_account_id,body_text,reply_to_id,created_at,logical_seq,delivery_state,reason)
                        VALUES('pending-text','chat',$peer,'waiting text',NULL,3,4,0,NULL);
                    """;
                cmd.Parameters.AddWithValue("$peer", peer);
                cmd.Parameters.AddWithValue("$device", new byte[16]);
                cmd.Parameters.AddWithValue("$group", group);
                cmd.Parameters.AddWithValue("$delivery", new byte[16]);
                cmd.Parameters.AddWithValue("$sealed", new byte[16]);
                cmd.Parameters.AddWithValue("$digest", new byte[48]);
                cmd.Parameters.AddWithValue("$pendingAttachment", Enumerable.Range(1, 16).Select(i => (byte)i).ToArray());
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
            Assert.Empty(chat.StagedFiles);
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
                cmd.CommandText = "SELECT COUNT(*) FROM pending_attachment_sends WHERE chat_id='chat';";
                Assert.Equal(0L, cmd.ExecuteScalar());
                cmd.CommandText = "SELECT COUNT(*) FROM pending_text_sends WHERE chat_id='chat';";
                Assert.Equal(0L, cmd.ExecuteScalar());
                return true;
            });
        }
        finally { CryptographicOperations.ZeroMemory(key); directory.Delete(true); }
    }
}
