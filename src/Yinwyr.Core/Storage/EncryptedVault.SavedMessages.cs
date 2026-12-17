namespace Yinwyr.Core.Storage;

public sealed partial class EncryptedVault
{
    private const int SavedMessageLimit = 1000;

    public bool SetMessageSaved(string chatId, string eventId, bool saved, long now)
    {
        return RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.Parameters.AddWithValue("$event", eventId);
            cmd.CommandText = """
                SELECT 1 FROM events e JOIN conversations c ON c.chat_id=e.chat_id
                WHERE e.chat_id=$chat AND e.event_id=$event AND e.event_type IN ('text','attachment')
                    AND e.is_withdrawn=0 AND e.is_deleted_local=0 AND e.expires_at IS NULL AND c.is_hidden_local=0;
                """;
            if (cmd.ExecuteScalar() is null) return false;
            if (!saved)
            {
                cmd.CommandText = "DELETE FROM saved_messages WHERE event_id=$event;";
                cmd.ExecuteNonQuery();
                return true;
            }
            cmd.CommandText = "SELECT 1 FROM saved_messages WHERE event_id=$event;";
            if (cmd.ExecuteScalar() is not null) return true;
            cmd.CommandText = "SELECT COUNT(*) FROM saved_messages;";
            if (Convert.ToInt32(cmd.ExecuteScalar()) >= SavedMessageLimit) return false;
            cmd.CommandText = "INSERT INTO saved_messages(event_id,saved_at) VALUES($event,$now);";
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
            return true;
        });
    }

    public IReadOnlyList<SavedMessageEntry> ReadSavedMessages(int offset, int count)
    {
        if (offset is < 0 or >= SavedMessageLimit || count is < 1 or > 50) throw new ArgumentOutOfRangeException();
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT e.chat_id,e.event_id,COALESCE(n.alias,p.display_name,substr(hex(c.peer_account_id),1,8)) AS chat_name,
                    substr(COALESCE(a.file_name,e.body_text),1,160) AS preview,s.saved_at
                FROM saved_messages s JOIN events e ON e.event_id=s.event_id
                    JOIN conversations c ON c.chat_id=e.chat_id
                    LEFT JOIN contacts p ON p.account_id=c.peer_account_id
                    LEFT JOIN contact_aliases n ON n.account_id=c.peer_account_id
                    LEFT JOIN message_attachments a ON a.event_id=e.event_id
                WHERE e.is_withdrawn=0 AND e.is_deleted_local=0 AND e.expires_at IS NULL AND c.is_hidden_local=0
                ORDER BY s.saved_at DESC,s.event_id DESC LIMIT $count OFFSET $offset;
                """;
            cmd.Parameters.AddWithValue("$count", count);
            cmd.Parameters.AddWithValue("$offset", offset);
            using var reader = cmd.ExecuteReader();
            var result = new List<SavedMessageEntry>();
            while (reader.Read()) result.Add(new SavedMessageEntry(reader.GetString(0), reader.GetString(1),
                reader.GetString(2), reader.GetString(3), reader.GetInt64(4)));
            return result;
        });
    }
}
