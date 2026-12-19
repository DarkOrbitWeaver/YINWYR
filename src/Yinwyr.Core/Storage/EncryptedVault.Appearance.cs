namespace Yinwyr.Core.Storage;

public readonly record struct AppearancePreferences(int TextPercent, bool EnterToSend, bool ReduceMotion, string Theme = "dark");

public sealed partial class EncryptedVault
{
    public AppearancePreferences ReadAppearance() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT text_percent, enter_to_send, reduce_motion, theme FROM local_appearance WHERE id=1;";
        using var row = cmd.ExecuteReader();
        return row.Read() ? new AppearancePreferences(row.GetInt32(0), row.GetBoolean(1), row.GetBoolean(2), row.GetString(3))
            : new AppearancePreferences(100, true, false, "dark");
    });

    public void SaveAppearance(AppearancePreferences appearance)
    {
        if (appearance.TextPercent is not (100 or 115 or 130))
            throw new ArgumentOutOfRangeException(nameof(appearance));
        if (appearance.Theme is not ("dark" or "snow"))
            throw new ArgumentOutOfRangeException(nameof(appearance));

        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO local_appearance(id, text_percent, enter_to_send, reduce_motion, theme)
                VALUES(1, $size, $enter, $motion, $theme)
                ON CONFLICT(id) DO UPDATE SET text_percent=excluded.text_percent,
                    enter_to_send=excluded.enter_to_send, reduce_motion=excluded.reduce_motion, theme=excluded.theme;
                """;
            cmd.Parameters.AddWithValue("$size", appearance.TextPercent);
            cmd.Parameters.AddWithValue("$enter", appearance.EnterToSend);
            cmd.Parameters.AddWithValue("$motion", appearance.ReduceMotion);
            cmd.Parameters.AddWithValue("$theme", appearance.Theme);
            cmd.ExecuteNonQuery();
        });
    }
}
