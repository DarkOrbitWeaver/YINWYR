namespace Yinwyr.Core.Storage;

public readonly record struct NotificationPreferences(bool Enabled, bool Sound);

public sealed partial class EncryptedVault
{
    public NotificationPreferences ReadNotificationPreferences() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT enabled, sound FROM local_notifications WHERE id=1;";
        using var row = cmd.ExecuteReader();
        return row.Read() ? new NotificationPreferences(row.GetBoolean(0), row.GetBoolean(1))
            : new NotificationPreferences(false, false);
    });

    public void SaveNotificationPreferences(NotificationPreferences preferences)
    {
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO local_notifications(id, enabled, sound)
                VALUES(1, $enabled, $sound)
                ON CONFLICT(id) DO UPDATE SET enabled=excluded.enabled, sound=excluded.sound;
                """;
            cmd.Parameters.AddWithValue("$enabled", preferences.Enabled);
            cmd.Parameters.AddWithValue("$sound", preferences.Sound);
            cmd.ExecuteNonQuery();
        });
    }
}