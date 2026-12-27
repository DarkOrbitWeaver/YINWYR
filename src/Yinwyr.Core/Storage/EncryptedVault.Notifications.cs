namespace Yinwyr.Core.Storage;

public readonly record struct NotificationPreferences(bool Enabled, bool Sound, bool ShowPreview = true);
public readonly record struct SoundPreferences(bool CallRingtone = true, bool CallCues = true);

public sealed partial class EncryptedVault
{
    // Messages stored since the last report, by chat. A sync pass that fails halfway has often stored some
    // already, so they are counted here and not by the pass.
    private readonly Dictionary<string, int> newMessages = [];

    internal void NoteNewMessage(string chatId)
    {
        lock (newMessages) newMessages[chatId] = newMessages.GetValueOrDefault(chatId) + 1;
    }

    // Leaves out what was read or taken back in the meantime.
    internal IReadOnlyList<InboxSyncChat> TakeNewMessages()
    {
        KeyValuePair<string, int>[] stored;
        lock (newMessages)
        {
            stored = [.. newMessages];
            newMessages.Clear();
        }
        return [.. stored.Select(chat => new InboxSyncChat(chat.Key,
                Math.Min(chat.Value, RunRead(conn => CountUnreadMessages(conn, chat.Key))),
                LoadConversation(chat.Key)?.IsMuted == true, ReadLatestIncomingPreview(chat.Key) ?? ""))
            .Where(chat => chat.Count > 0)];
    }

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
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT e.event_type, e.body_text, a.caption, a.file_name
                FROM events e LEFT JOIN message_attachments a ON a.event_id=e.event_id
                WHERE e.chat_id=$chat AND e.event_type IN ('text','attachment') AND e.is_withdrawn=0
                    AND e.is_deleted_local=0 AND e.expires_at IS NULL
                    AND e.author_account_id<>(SELECT account_id FROM account_meta WHERE id=1)
                ORDER BY e.created_at DESC, e.logical_seq DESC, e.event_id DESC LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$chat", chatId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            if (reader.GetString(0) == "text") return reader.GetString(1);
            return !reader.IsDBNull(2) && reader.GetString(2).Length > 0 ? reader.GetString(2)
                : !reader.IsDBNull(3) ? reader.GetString(3) : "Attachment";
        });
    }

    public SoundPreferences ReadSoundPreferences() => RunRead(conn =>
    {
        using var check = conn.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='local_sounds';";
        if (Convert.ToInt64(check.ExecuteScalar()) == 0) return new SoundPreferences(true, true);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT call_ringtone, call_cues FROM local_sounds WHERE id=1;";
        using var row = cmd.ExecuteReader();
        return row.Read() ? new SoundPreferences(row.GetBoolean(0), row.GetBoolean(1)) : new SoundPreferences(true, true);
    });

    public void SaveSoundPreferences(SoundPreferences preferences) => RunWriteTransaction((conn, tx) =>
    {
        using var ddl = conn.CreateCommand();
        ddl.Transaction = tx;
        ddl.CommandText = "CREATE TABLE IF NOT EXISTS local_sounds (id INTEGER PRIMARY KEY CHECK(id=1), call_ringtone INTEGER NOT NULL, call_cues INTEGER NOT NULL);";
        ddl.ExecuteNonQuery();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO local_sounds(id, call_ringtone, call_cues) VALUES(1, $r, $c) ON CONFLICT(id) DO UPDATE SET call_ringtone=$r, call_cues=$c;";
        cmd.Parameters.AddWithValue("$r", preferences.CallRingtone ? 1 : 0);
        cmd.Parameters.AddWithValue("$c", preferences.CallCues ? 1 : 0);
        cmd.ExecuteNonQuery();
    });
}
