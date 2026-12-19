namespace Yinwyr.Core.Storage;

public readonly record struct NotificationPreferences(bool Enabled, bool Sound, bool ShowPreview = true);

public sealed partial class EncryptedVault
{
    public NotificationPreferences ReadNotificationPreferences() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT enabled, sound, show_previews FROM local_notifications WHERE id=1;";
        using var row = cmd.ExecuteReader();
        return row.Read() ? new NotificationPreferences(row.GetBoolean(0), row.GetBoolean(1), row.GetBoolean(2))
            : new NotificationPreferences(false, false, true);
    });

    public void SaveNotificationPreferences(NotificationPreferences preferences)
    {
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO local_notifications(id, enabled, sound, show_previews)
                VALUES(1, $enabled, $sound, $previews)
                ON CONFLICT(id) DO UPDATE SET enabled=excluded.enabled, sound=excluded.sound,
                    show_previews=excluded.show_previews;
                """;
            cmd.Parameters.AddWithValue("$enabled", preferences.Enabled);
            cmd.Parameters.AddWithValue("$sound", preferences.Sound);
            cmd.Parameters.AddWithValue("$previews", preferences.ShowPreview);
            cmd.ExecuteNonQuery();
        });
    }

    // Notification text is read only after the vault is unlocked. The caller decides
    // whether the user's preview privacy setting permits showing it.
    public string? ReadLatestIncomingPreview(string chatId)
    {
        if (chatId.Length != 64) return null;
        return RunRead(conn =>
        {
            byte[]? ownAccount = null;
            using (var own = conn.CreateCommand())
            {
                own.CommandText = "SELECT account_id FROM account_meta WHERE id=1;";
                if (own.ExecuteScalar() is byte[] id) ownAccount = id;
            }
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT e.author_account_id, e.event_type, e.body_text, a.caption, a.file_name
                FROM events e LEFT JOIN message_attachments a ON a.event_id=e.event_id AND a.chat_id=e.chat_id
                WHERE e.chat_id=$chat AND e.is_withdrawn=0 AND e.is_deleted_local=0 AND e.expires_at IS NULL
                ORDER BY e.created_at DESC, e.logical_seq DESC, e.event_id DESC LIMIT 12;
                """;
            cmd.Parameters.AddWithValue("$chat", chatId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                byte[] author = (byte[])reader[0];
                if (ownAccount is not null && author.AsSpan().SequenceEqual(ownAccount)) continue;
                if (reader.GetString(1) == "text") return reader.IsDBNull(2) ? null : reader.GetString(2);
                return !reader.IsDBNull(3) && reader.GetString(3).Length > 0 ? reader.GetString(3)
                    : !reader.IsDBNull(4) ? reader.GetString(4) : "Attachment";
            }
            return null;
        });
    }
}
