namespace Yinwyr.Core.Storage;

public readonly record struct AppearancePreferences(int TextPercent, bool EnterToSend, bool ReduceMotion, string Theme = "dark");

public enum ChatWallpaperKind { Theme, Plain, Moontrail, Snowfield, NightPines, Custom, Inherit }

public sealed record ChatWallpaperPreference(ChatWallpaperKind Kind, byte[]? Image = null);

public sealed partial class EncryptedVault
{
    public const int MaxWallpaperImageBytes = 2 * 1024 * 1024;

    public ChatWallpaperPreference ReadChatWallpaper() => ReadWallpaper(null) ?? new(ChatWallpaperKind.Theme);

    public ChatWallpaperPreference? ReadChatWallpaperOverride(string chatId) => ReadWallpaper(chatId);

    private ChatWallpaperPreference? ReadWallpaper(string? chatId) => RunRead<ChatWallpaperPreference?>(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = chatId is null
            ? "SELECT kind, image, length(image) FROM local_chat_wallpaper WHERE id=1;"
            : """
              SELECT w.kind, w.image, length(w.image) FROM chat_wallpaper_overrides w
              JOIN conversations c ON c.chat_id=w.chat_id WHERE w.chat_id=$chat AND c.is_hidden_local=0;
              """;
        if (chatId is not null) cmd.Parameters.AddWithValue("$chat", chatId);
        using var row = cmd.ExecuteReader();
        if (!row.Read()) return null;
        var kind = (ChatWallpaperKind)row.GetInt32(0);
        if (kind is < ChatWallpaperKind.Theme or > ChatWallpaperKind.Custom) return null;
        if (kind != ChatWallpaperKind.Custom) return new ChatWallpaperPreference(kind);
        if (row.IsDBNull(2) || row.GetInt64(2) is < 4 or > MaxWallpaperImageBytes)
            return null;
        return new ChatWallpaperPreference(kind, row.GetFieldValue<byte[]>(1));
    });

    public void SaveChatWallpaper(ChatWallpaperPreference wallpaper) => SaveWallpaper(null, wallpaper);

    public bool SaveChatWallpaperOverride(string chatId, ChatWallpaperPreference wallpaper) => SaveWallpaper(chatId, wallpaper);

    private bool SaveWallpaper(string? chatId, ChatWallpaperPreference wallpaper)
    {
        if (wallpaper.Kind is < ChatWallpaperKind.Theme or > ChatWallpaperKind.Inherit ||
            (chatId is null && wallpaper.Kind == ChatWallpaperKind.Inherit) ||
            (wallpaper.Kind == ChatWallpaperKind.Custom
                ? wallpaper.Image is not { Length: >= 4 and <= MaxWallpaperImageBytes } image ||
                    !image.AsSpan().StartsWith(new byte[] { 0xff, 0xd8, 0xff })
                : wallpaper.Image is not null))
            throw new ArgumentException("Invalid chat wallpaper.", nameof(wallpaper));

        return RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            if (chatId is not null)
            {
                cmd.Parameters.AddWithValue("$chat", chatId);
                if (wallpaper.Kind == ChatWallpaperKind.Inherit)
                {
                    cmd.CommandText = "DELETE FROM chat_wallpaper_overrides WHERE chat_id=$chat;";
                    cmd.ExecuteNonQuery();
                    return true;
                }
            }
            cmd.CommandText = chatId is null ? """
                INSERT INTO local_chat_wallpaper(id, kind, image) VALUES(1, $kind, $image)
                ON CONFLICT(id) DO UPDATE SET kind=excluded.kind, image=excluded.image;
                """ : """
                INSERT INTO chat_wallpaper_overrides(chat_id, kind, image)
                SELECT chat_id, $kind, $image FROM conversations WHERE chat_id=$chat AND is_hidden_local=0
                ON CONFLICT(chat_id) DO UPDATE SET kind=excluded.kind, image=excluded.image;
                """;
            cmd.Parameters.AddWithValue("$kind", (int)wallpaper.Kind);
            cmd.Parameters.AddWithValue("$image", (object?)wallpaper.Image ?? DBNull.Value);
            return cmd.ExecuteNonQuery() == 1;
        });
    }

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
