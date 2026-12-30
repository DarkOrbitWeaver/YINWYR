using Microsoft.Data.Sqlite;

namespace Yinwyr.Core.Storage;

public sealed partial class EncryptedVault
{
    public StoredConversation? LoadConversation(string chatId)
    {
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT chat_id, peer_account_id, group_id_hex, is_pinned, is_muted, is_archived, last_activity, conversation_kind
                FROM conversations WHERE chat_id = $chat AND is_hidden_local = 0;
                """;
            cmd.Parameters.AddWithValue("$chat", chatId);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadStoredConversation(reader) : null;
        });
    }

    public IReadOnlyList<StoredConversation> LoadConversations()
    {
        return RunRead(conn =>
        {
            var result = new List<StoredConversation>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT chat_id, peer_account_id, group_id_hex, is_pinned, is_muted, is_archived, last_activity, conversation_kind
                FROM conversations WHERE is_hidden_local = 0 ORDER BY last_activity DESC, chat_id;
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) result.Add(ReadStoredConversation(reader));
            return result;
        });
    }

    private static StoredConversation ReadStoredConversation(Microsoft.Data.Sqlite.SqliteDataReader reader) =>
        new(
            (string)reader["chat_id"],
            (byte[])reader["peer_account_id"],
            Convert.FromHexString((string)reader["group_id_hex"]),
            Convert.ToInt32(reader["is_pinned"]) != 0,
            Convert.ToInt32(reader["is_muted"]) != 0,
            Convert.ToInt32(reader["is_archived"]) != 0,
            Convert.ToInt64(reader["last_activity"]),
            (ConversationKind)Convert.ToInt32(reader["conversation_kind"]));

    internal static void RevealConversationInTx(SqliteConnection conn, SqliteTransaction tx, string chatId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE conversations SET is_hidden_local=0 WHERE chat_id=$chat;";
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.ExecuteNonQuery();
    }

    public bool DeleteLocalConversation(string chatId, long now) =>
        DeleteLocalChats([(chatId, ConversationKind.Direct)], now);

    public bool DeleteLocalChats(IReadOnlyList<(string Id, ConversationKind Kind)> selected, long now)
    {
        var chats = selected.ToArray();
        if (chats.Length == 0 || chats.Select(c => c.Id).Distinct().Count() != chats.Length) return false;
        return RunWriteTransaction((conn, tx) =>
        {
            using var check = conn.CreateCommand();
            check.Transaction = tx;
            check.CommandText = "SELECT conversation_kind FROM conversations WHERE chat_id=$id AND is_hidden_local=0;";
            var id = check.Parameters.Add("$id", SqliteType.Text);
            foreach (var chat in chats)
            {
                if (chat.Kind is not (ConversationKind.Direct or ConversationKind.Group)) return false;
                id.Value = chat.Id;
                if (check.ExecuteScalar() is not long kind || kind != (long)chat.Kind) return false;
            }
            foreach (var chat in chats)
                ClearLocalChat(conn, tx, chat.Id, chat.Kind, now);
            return true;
        });
    }

    private static void ClearLocalChat(SqliteConnection conn, SqliteTransaction tx, string chatId, ConversationKind kind, long now)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.CommandText = """
            INSERT INTO deleted_suppression(event_id,chat_id,suppressed_at)
                SELECT event_id,chat_id,$now FROM events WHERE chat_id=$chat AND event_type IN ('text','attachment')
                ON CONFLICT(event_id) DO NOTHING;
            UPDATE events SET is_deleted_local=1,is_unread=0,body_text='',reply_to_id=NULL
                WHERE chat_id=$chat AND event_type IN ('text','attachment');
            DELETE FROM event_reactions WHERE event_id IN (SELECT event_id FROM events WHERE chat_id=$chat);
            """;
        cmd.ExecuteNonQuery();
        // Keep group membership, drafts and delivery state. Cleared event IDs still suppress duplicates.
        if (kind == ConversationKind.Group) return;
        cmd.CommandText = """
            DELETE FROM outbox_attempts WHERE event_id IN
                (SELECT event_id FROM events WHERE chat_id=$chat AND event_type IN ('text','attachment'))
                AND status NOT IN ('Sealed','Queued','WaitingProof','Uncertain');
            DELETE FROM events WHERE chat_id=$chat AND event_type IN ('text','attachment')
                AND NOT EXISTS (SELECT 1 FROM outbox_attempts o WHERE o.event_id=events.event_id);
            DELETE FROM staged_attachments WHERE id IN (SELECT attachment_id FROM draft_attachments WHERE chat_id=$chat);
            DELETE FROM staged_attachments WHERE id IN (SELECT attachment_id FROM pending_attachment_sends WHERE chat_id=$chat);
            DELETE FROM pending_attachment_sends WHERE chat_id=$chat;
            DELETE FROM pending_text_sends WHERE chat_id=$chat;
            DELETE FROM drafts WHERE chat_id=$chat;
            DELETE FROM chat_wallpaper_overrides WHERE chat_id=$chat;
            DELETE FROM pending_message_controls WHERE chat_id=$chat AND kind<>3;
            UPDATE conversations SET is_hidden_local=1,is_pinned=0,last_activity=0 WHERE chat_id=$chat;
            """;
        cmd.ExecuteNonQuery();
        // Sealed outbox ciphertext remains retryable. Queued plaintext and unsent attachment drafts are cancelled
        // so a deleted chat leaves nothing behind and cannot send later.
    }

    public bool ReopenLocalConversationForPeer(byte[] peerId)
    {
        if (peerId.Length != 32) return false;
        return RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE conversations SET is_hidden_local=0 WHERE peer_account_id=$peer AND is_hidden_local=1
                    AND conversation_kind=0 AND is_archived=0 AND (SELECT COUNT(*) FROM conversations WHERE peer_account_id=$peer
                        AND conversation_kind=0
                        AND is_hidden_local=1 AND is_archived=0)=1;
                """;
            cmd.Parameters.AddWithValue("$peer", peerId);
            return cmd.ExecuteNonQuery() == 1;
        });
    }

    private static void PurgeDeletedEventIfSettledInTx(SqliteConnection conn, SqliteTransaction tx, string eventId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DELETE FROM outbox_attempts WHERE event_id=$id
                AND status NOT IN ('Sealed','Queued','WaitingProof','Uncertain')
                AND EXISTS (SELECT 1 FROM events WHERE event_id=$id AND is_deleted_local=1);
            DELETE FROM events WHERE event_id=$id AND is_deleted_local=1
                AND NOT EXISTS (SELECT 1 FROM outbox_attempts WHERE event_id=$id);
            """;
        cmd.Parameters.AddWithValue("$id", eventId);
        cmd.ExecuteNonQuery();
    }
}
